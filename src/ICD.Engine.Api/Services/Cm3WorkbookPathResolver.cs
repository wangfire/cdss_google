using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Infrastructure.Cm3.Snapshot;
using ICD.Engine.Matching.Cm3.ReferralGraph;

namespace ICD.Engine.Api.Services;

/// <summary>
/// Web API 专用 CM3 知识快照管理器（V1.0 §9.3 / M3→M4 闭环）：
/// - 有数据库配置时优先从 SQL Server 已激活的 CM3_INDEX 版本加载；
/// - 未配库或库中暂无激活版本时优雅回退到文件级只读工作簿快照；
/// - 底层委托 ManagedCm3KnowledgeSnapshotProvider 执行预加载校验后原子切换，失败严格保留旧快照，并发无锁读。
/// </summary>
public sealed class ApiCm3KnowledgeSnapshotProvider : ICm3KnowledgeSnapshotProvider
{
    private readonly ManagedCm3KnowledgeSnapshotProvider _managed;
    private readonly ICm3KnowledgeStore? _store;
    private volatile string _snapshotSource = "Unavailable";
    private int _normalizedDirectiveCount;

    public bool IsAvailable => _managed.HasActiveSnapshot;
    public bool PersistenceConfigured => _store is not null;
    public string SnapshotSource => _snapshotSource;
    public string? UnavailableReason { get; private set; }
    public string? ResolvedWorkbookPath { get; }
    public int NormalizedDirectiveCount => Volatile.Read(ref _normalizedDirectiveCount);

    public ApiCm3KnowledgeSnapshotProvider(
        string configuredPath,
        string contentRootPath,
        ICm3KnowledgeStore? store = null)
    {
        _store = store;
        var resolved = ResolveWorkbookPath(configuredPath, contentRootPath);
        ResolvedWorkbookPath = resolved;

        Cm3KnowledgeSnapshot? fileSnapshot = null;
        if (resolved is null)
        {
            UnavailableReason = $"未找到 CM3 索引工作簿：{configuredPath}";
        }
        else
        {
            try
            {
                fileSnapshot = new FileCm3KnowledgeSnapshotProvider(resolved).GetActiveSnapshot();
                _snapshotSource = "File";
                Volatile.Write(ref _normalizedDirectiveCount, Cm3ReferralGraphBuilder.GetOrBuild(fileSnapshot).Summary.TotalDirectives);
            }
            catch (Exception ex)
            {
                UnavailableReason = $"CM3 索引工作簿加载失败：{ex.GetType().Name} - {ex.Message}";
            }
        }

        _managed = new ManagedCm3KnowledgeSnapshotProvider(store, fileSnapshot);
    }

    public ApiCm3KnowledgeSnapshotProvider(Cm3KnowledgeSnapshot snapshot, ICm3KnowledgeStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _store = store;
        _managed = new ManagedCm3KnowledgeSnapshotProvider(store, snapshot);
        _snapshotSource = snapshot.Version.VersionId.StartsWith("CM3_INDEX:db:", StringComparison.Ordinal) ? "Database" : "File";
        Volatile.Write(ref _normalizedDirectiveCount, Cm3ReferralGraphBuilder.GetOrBuild(snapshot).Summary.TotalDirectives);
    }

    public Cm3KnowledgeSnapshot GetActiveSnapshot()
    {
        if (!_managed.HasActiveSnapshot)
            throw new InvalidOperationException(UnavailableReason ?? "CM3 知识快照未就绪。");
        return _managed.GetActiveSnapshot();
    }

    /// <summary>启动时尝试优先加载数据库已激活的 CM3_INDEX 版本；失败或无激活版本时静默保留文件快照。</summary>
    public async Task<(bool Switched, string Message)> InitializeFromStoreAsync(CancellationToken ct = default)
    {
        if (_store is null)
            return (false, "未配置 CM3 数据库持久化存储，使用文件级只读快照。");

        var (switched, msg) = await _managed.TryReloadActiveAsync(ct).ConfigureAwait(false);
        if (switched)
        {
            RefreshMetadataFromActive("Database");
            UnavailableReason = null;
        }
        return (switched, msg);
    }

    public async Task<(bool Switched, string Message)> ReloadActiveFromStoreAsync(CancellationToken ct = default)
    {
        if (_store is null)
            return (false, "未配置 CM3 数据库持久化存储。");

        var (switched, msg) = await _managed.TryReloadActiveAsync(ct).ConfigureAwait(false);
        if (switched)
        {
            RefreshMetadataFromActive("Database");
            UnavailableReason = null;
        }
        return (switched, msg);
    }

    /// <summary>
    /// 激活或一键回退到指定历史 CM3_INDEX 版本并原子切换进程内快照；失败保留旧快照并返回明确错误类别。
    /// </summary>
    public async Task<(bool Switched, int SuggestedHttpStatus, string Message)> SwitchToVersionAsync(
        long targetVersionId,
        bool isRollback,
        CancellationToken ct = default)
    {
        if (_store is null)
            return (false, 503, "未配置 CM3 数据库持久化存储。");

        // 先做一次只读前置探针以区分 400(跨类型) 与 404(不存在)，同时绝不改动现有内存快照
        try
        {
            var probe = await _store.LoadSnapshotByVersionIdAsync(targetVersionId, ct).ConfigureAwait(false);
            if (probe is null)
                return (false, 404, $"未找到 CM3 版本 Id={targetVersionId}，已保留旧快照。");
        }
        catch (ArgumentException ex)
        {
            return (false, 400, ex.Message);
        }
        catch (KeyNotFoundException ex)
        {
            return (false, 404, ex.Message);
        }
        catch (Exception ex)
        {
            return (false, 409, $"预加载校验 CM3 版本 Id={targetVersionId} 失败（已保留旧快照）：{ex.GetType().Name} - {ex.Message}");
        }

        var (switched, msg) = await _managed.TrySwitchToVersionAsync(targetVersionId, isRollback, ct).ConfigureAwait(false);
        if (switched)
        {
            RefreshMetadataFromActive("Database");
            UnavailableReason = null;
            return (true, 200, msg);
        }

        return (false, 409, msg);
    }

    private void RefreshMetadataFromActive(string source)
    {
        var snap = _managed.GetActiveSnapshot();
        _snapshotSource = source;
        Volatile.Write(ref _normalizedDirectiveCount, Cm3ReferralGraphBuilder.GetOrBuild(snap).Summary.TotalDirectives);
    }

    public static string? ResolveWorkbookPath(string? configuredPath, string? contentRootPath)
    {
        var relative = string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine("knowledge", "CM3手术索引表.xlsx")
            : configuredPath.Trim();

        if (Path.IsPathRooted(relative))
            return File.Exists(relative) ? Path.GetFullPath(relative) : null;

        var seeds = new[]
        {
            contentRootPath,
            Directory.GetCurrentDirectory(),
            AppContext.BaseDirectory
        };

        foreach (var seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed)) continue;
            var dir = new DirectoryInfo(seed);
            for (var depth = 0; depth < 8 && dir is not null; depth++)
            {
                var candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
                dir = dir.Parent;
            }
        }

        return null;
    }
}
