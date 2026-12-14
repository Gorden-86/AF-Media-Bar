// 后台读取边界：发现网易云进程并独占其读取器；多个候选只接受恰好一个完整有效的播放进程。
// 双读/多进程/失败关闭思路参考 EricHongXDD/ChassisCanvas；该项目无许可证，本实现只借鉴设计，不复制代码。
using System.Diagnostics;
using AFMediaBar.Classes.Models;
using AFMediaBar.Classes.Services.Media.Readers;
using AFMediaBar.Classes.Services.Media.Sources.Shared;

namespace AFMediaBar.Classes.Services.Media.Sources.NetEase;

/// <summary>一次网易云进程读取，允许独立测试取消和资源释放而不访问真实进程。</summary>
internal interface INetEaseMemoryReader : IDisposable
{
    (PlayerInfo? Info, int ProcessId) Read(MediaSnapshot session);
}

/// <summary>
/// 在进程变化或退出时替换并释放网易云读取器；多个进程只有恰好一个有效播放者时才发布。
/// 读取器跟着进程身份走，不跟着"这一轮有没有读到曲目"走：客户端起来了但还没开始播放是很常见的状态，
/// 一次空读就重建会让它一直做全模块特征码扫描。
/// Replaces and disposes the NetEase reader when the process changes or exits, and publishes only when exactly one process is a valid player.
/// A reader follows its process identity, not whether one round happened to read a track: a client that has started but not played yet is a
/// normal state, and rebuilding on every empty read would keep it scanning module memory forever.
/// </summary>
internal sealed class NetEaseMemoryReader : INetEaseMemoryReader
{
    private const int MaximumCandidates = 8;
    private readonly Func<string, int, (IReadOnlyList<ProcessIdentity.Candidate> Candidates, int? UnreadableProcessId)> _findCandidates;

    /// <summary>
    /// 一个进程一个读取器。网易云同时跑好几个同名进程，静默时判断不出谁是播放器，所以先都留着，
    /// 谁先报出曲目再收窄到谁。
    /// One reader per process. NetEase runs several same-named processes, and while none of them reports a track there is no way to tell
    /// which one is the player, so they are all kept until one of them reports.
    /// </summary>
    private readonly List<(NetEase Reader, int ProcessId)> _attached = [];

    /// <summary>
    /// 停止路径在释放线程上跑，轮询在另一个线程上跑，两边都会动附加列表；锁只护集合本身。
    /// The stop path disposes from its own thread while the poll runs on another; both touch the attachment list, so the list is guarded.
    /// </summary>
    private readonly object _gate = new();

    public NetEaseMemoryReader()
        : this(ProcessIdentity.Find)
    {
    }

    /// <summary>
    /// 用注入的进程发现替代真实枚举，便于测试「客户端没开」这条路径而不依赖本机是否装了网易云。
    /// </summary>
    /// <remarks>
    /// Uses an injected process lookup instead of the real enumeration, so the "client not running" path can be tested without
    /// depending on whether NetEase is installed on the machine.
    /// </remarks>
    internal NetEaseMemoryReader(
        Func<string, int, (IReadOnlyList<ProcessIdentity.Candidate> Candidates, int? UnreadableProcessId)> findCandidates) =>
        _findCandidates = findCandidates;

    public (PlayerInfo? Info, int ProcessId) Read(MediaSnapshot session)
    {
        lock (_gate)
        {
            return ReadCore(session);
        }
    }

    private (PlayerInfo? Info, int ProcessId) ReadCore(MediaSnapshot session)
    {
        var expectedTitle = session.IsConnected ? session.Title : null;
        var expectedArtist = session.IsConnected ? session.Artist : null;
        var expectedDuration = session.IsConnected && session.Duration > 0 ? session.Duration : (double?)null;

        if (_attached.Count == 0)
            AttachCandidates();

        if (_attached.Count == 0)
            return (null, 0);

        // 读一遍，顺手把进程退出了或者读内存抛异常的读取器清掉；这两种才说明读取器真的失效了。
        var readings = new List<(NetEase Reader, PlayerInfo? Info, int ProcessId)>(_attached.Count);
        foreach (var (reader, processId) in _attached)
        {
            if (!ProcessIdentity.IsExpectedImage(processId, "cloudmusic.exe", out _))
            {
                reader.Dispose();
                continue;
            }

            var (info, faulted) = Read(reader, expectedTitle, expectedArtist, expectedDuration);
            if (faulted)
            {
                reader.Dispose();
                continue;
            }

            readings.Add((reader, info, processId));
        }

        _attached.Clear();
        _attached.AddRange(readings.Select(item => (item.Reader, item.ProcessId)));

        if (readings.Count == 0)
            return (null, 0);

        var chosen = SelectCandidate(readings.Select(item => item.Info?.Title ?? string.Empty).ToList());
        if (chosen < 0)
        {
            // 几个进程同时静默，或者同时报出不同曲目：这一轮判不出唯一播放器。读取器留着等下一轮，
            // 丢掉就意味着下一轮又要对每个进程各扫一遍模块内存。
            // Several silent processes, or several reporting different tracks: this round cannot name a single player. Keep the
            // readers for the next round — dropping them would scan each process's module memory again.
            return (null, readings.Min(item => item.ProcessId));
        }

        for (var index = 0; index < readings.Count; index++)
        {
            if (index != chosen)
                readings[index].Reader.Dispose();
        }

        _attached.Clear();
        _attached.Add((readings[chosen].Reader, readings[chosen].ProcessId));
        return (readings[chosen].Info, readings[chosen].ProcessId);
    }

    /// <summary>
    /// 发现同名进程并逐个附加。构造读取器要做特征码扫描，只在这里做，轮询里不再重复。
    /// Discovers same-named processes and attaches to each. Building a reader scans module memory, so it only happens here, never in the poll loop.
    /// </summary>
    private void AttachCandidates()
    {
        var (candidates, unreadableProcessId) = _findCandidates("cloudmusic.exe", MaximumCandidates);
        if (candidates.Count == 0)
        {
            if (unreadableProcessId is { } processId)
                MediaReadDiagnostics.Report("netease", "attach", "无法验证进程映像", processId, "cloudmusic.exe");
            return;
        }

        foreach (var candidate in candidates)
        {
            NetEase? reader = null;
            try
            {
                if (!ProcessIdentity.IsExpectedImage(candidate.ProcessId, "cloudmusic.exe", out _))
                    continue;
                reader = new NetEase(candidate.ProcessId);
                _attached.Add((reader, candidate.ProcessId));
                MediaReadDiagnostics.Info("netease", $"已附加 pid={candidate.ProcessId}");
            }
            catch (Exception exception)
            {
                reader?.Dispose();
                MediaReadDiagnostics.Report("netease", "attach", "读取器创建失败", candidate.ProcessId,
                    "cloudmusic.exe", exception);
            }
        }

        if (_attached.Count == 0)
            MediaReadDiagnostics.Report("netease", "attach", "没有可附加的候选", 0, "cloudmusic.exe");
    }

    /// <summary>
    /// 从候选中选出唯一的播放器：优先带元数据的候选（它更能证明这是正在播放的客户端），
    /// 都只有时间轴时必须恰好一个，其余情况一律判为歧义而不发布。
    /// Picks the single player out of the candidates: a candidate carrying metadata wins because only it proves this is the client
    /// actually playing, and when every candidate has a bare timeline exactly one of them is required; anything else is ambiguous.
    /// </summary>
    /// <param name="titles">各候选读到的曲名。/ Title read from each candidate.</param>
    /// <returns>选中的下标；无法唯一确定时为 -1。/ Index of the pick, or -1 when it cannot be determined uniquely.</returns>
    internal static int SelectCandidate(IReadOnlyList<string> titles)
    {
        var withMetadata = new List<int>();
        for (var index = 0; index < titles.Count; index++)
        {
            if (!string.IsNullOrWhiteSpace(titles[index]))
                withMetadata.Add(index);
        }

        if (withMetadata.Count == 1)
            return withMetadata[0];
        return withMetadata.Count == 0 && titles.Count == 1 ? 0 : -1;
    }

    /// <summary>
    /// 读一次播放状态。返回的 Faulted 用来区分"没在播"和"读内存失败"：
    /// 前者是正常状态，读取器还可以继续用；后者说明读取器跟着进程一起失效了。
    /// Reads the playback state once. Faulted separates "nothing playing" — a normal state where the reader stays usable —
    /// from "the read itself failed", which means the reader died with the process.
    /// </summary>
    private static (PlayerInfo? Info, bool Faulted) Read(NetEase reader, string? expectedTitle, string? expectedArtist,
        double? expectedDuration)
    {
        try
        {
            return (reader.GetPlayerInfo(expectedTitle, expectedArtist, expectedDuration), false);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[NetEaseMemoryReader] Read failed: {exception.Message}");
            return (null, true);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var (reader, _) in _attached)
                reader.Dispose();
            _attached.Clear();
        }
    }
}
