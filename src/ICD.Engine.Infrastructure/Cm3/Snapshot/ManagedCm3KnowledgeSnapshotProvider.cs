using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Infrastructure.Cm3.Snapshot;

/// <summary>
/// 支持并发无锁读、预加载校验后原子切换与失败保旧快照的 CM3 知识快照提供者（V1.0 §9.3 / M3）。
/// </summary>
public sealed class ManagedCm3KnowledgeSnapshotProvider : ICm3KnowledgeSnapshotProvider
{
    private readonly ICm3KnowledgeStore? _store;
    private readonly SemaphoreSlim _switchLock = new(1, 1);
    private volatile Cm3KnowledgeSnapshot? _current;

    public ManagedCm3KnowledgeSnapshotProvider(ICm3KnowledgeStore? store, Cm3KnowledgeSnapshot? initialSnapshot = null)
    {
        _store = store;
        _current = initialSnapshot;
    }

    public bool HasActiveSnapshot => _current is not null;

    public Cm3KnowledgeSnapshot GetActiveSnapshot()
    {
        var snap = _current;
        if (snap is null)
            throw new InvalidOperationException("CM3 知识快照尚未初始化或加载。");
        return snap;
    }

    /// <summary>
    /// 从持久化存储加载当前激活版本并原子切换；若加载或校验失败，严格保留旧快照不受影响。
    /// </summary>
    public async Task<(bool Switched, string Message)> TryReloadActiveAsync(CancellationToken ct = default)
    {
        if (_store is null)
            return (false, "未配置 CM3 持久化存储，保留现有快照。");

        await _switchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var candidate = await _store.LoadActiveSnapshotAsync(ct).ConfigureAwait(false);
            return ValidateAndSwap(candidate, "未发现已激活的 CM3_INDEX 版本，保留旧快照。");
        }
        catch (Exception ex)
        {
            return (false, $"加载激活 CM3 快照失败（已保留旧快照）：{ex.GetType().Name} - {ex.Message}");
        }
        finally
        {
            _switchLock.Release();
        }
    }

    /// <summary>
    /// 激活/回退到指定历史 Validated 版本并原子切换进程内快照；任何一步失败均保留旧快照。
    /// </summary>
    public async Task<(bool Switched, string Message)> TrySwitchToVersionAsync(long targetVersionId, bool isRollback = false, CancellationToken ct = default)
    {
        if (_store is null)
            return (false, "未配置 CM3 持久化存储。");

        await _switchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 先预加载并校验目标版本快照；校验失败绝不触碰数据库激活状态或旧内存快照
            var candidate = await _store.LoadSnapshotByVersionIdAsync(targetVersionId, ct).ConfigureAwait(false);
            if (!IsSnapshotHealthy(candidate, out var reason))
                return (false, $"目标 CM3 版本 Id={targetVersionId} 校验失败（已保留旧快照）：{reason}");

            if (isRollback)
                await _store.RollbackToVersionAsync(targetVersionId, ct).ConfigureAwait(false);
            else
                await _store.ActivateVersionAsync(targetVersionId, ct).ConfigureAwait(false);

            Interlocked.Exchange(ref _current, candidate!);
            return (true, $"已原子切换至 CM3 快照 {candidate!.Version.VersionId}（nodes={candidate.NodesById.Count}）。");
        }
        catch (Exception ex)
        {
            return (false, $"切换 CM3 快照失败（已保留旧快照）：{ex.GetType().Name} - {ex.Message}");
        }
        finally
        {
            _switchLock.Release();
        }
    }

    private (bool Switched, string Message) ValidateAndSwap(Cm3KnowledgeSnapshot? candidate, string nullMessage)
    {
        if (candidate is null)
            return (false, nullMessage);

        if (!IsSnapshotHealthy(candidate, out var reason))
            return (false, $"新快照校验未通过（已保留旧快照）：{reason}");

        Interlocked.Exchange(ref _current, candidate);
        return (true, $"已原子切换至 CM3 快照 {candidate.Version.VersionId}（nodes={candidate.NodesById.Count}）。");
    }

    private static bool IsSnapshotHealthy(Cm3KnowledgeSnapshot? snapshot, out string reason)
    {
        if (snapshot is null)
        {
            reason = "快照为空";
            return false;
        }
        if (snapshot.NodesById.Count == 0 || snapshot.RootIds.Length == 0)
        {
            reason = "节点或根节点数量为 0";
            return false;
        }
        if (string.IsNullOrWhiteSpace(snapshot.Version.VersionId) || string.IsNullOrWhiteSpace(snapshot.Version.Sha256))
        {
            reason = "版本标识或 SHA-256 缺失";
            return false;
        }
        reason = string.Empty;
        return true;
    }
}
