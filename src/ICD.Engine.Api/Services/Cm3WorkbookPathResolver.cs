using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Infrastructure.Cm3.Snapshot;
using ICD.Engine.Matching.Cm3.ReferralGraph;

namespace ICD.Engine.Api.Services;

/// <summary>
/// 定位并加载 CM3 索引工作簿的只读提供者；若文件暂不可用，不阻塞原有诊断服务启动。
/// </summary>
public sealed class ApiCm3KnowledgeSnapshotProvider : ICm3KnowledgeSnapshotProvider
{
    private readonly Cm3KnowledgeSnapshot? _snapshot;

    public bool IsAvailable => _snapshot is not null;
    public string? UnavailableReason { get; }
    public string? ResolvedWorkbookPath { get; }
    public int NormalizedDirectiveCount { get; }

    public ApiCm3KnowledgeSnapshotProvider(string configuredPath, string contentRootPath)
    {
        var resolved = ResolveWorkbookPath(configuredPath, contentRootPath);
        ResolvedWorkbookPath = resolved;
        if (resolved is null)
        {
            UnavailableReason = $"未找到 CM3 索引工作簿：{configuredPath}";
            return;
        }

        try
        {
            var inner = new FileCm3KnowledgeSnapshotProvider(resolved);
            _snapshot = inner.GetActiveSnapshot();
            NormalizedDirectiveCount = Cm3ReferralGraphBuilder.Build(_snapshot).Summary.TotalDirectives;
        }
        catch (Exception ex)
        {
            UnavailableReason = $"CM3 索引工作簿加载失败：{ex.GetType().Name} - {ex.Message}";
        }
    }

    public ApiCm3KnowledgeSnapshotProvider(Cm3KnowledgeSnapshot snapshot)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        NormalizedDirectiveCount = Cm3ReferralGraphBuilder.Build(_snapshot).Summary.TotalDirectives;
    }

    public Cm3KnowledgeSnapshot GetActiveSnapshot()
    {
        if (_snapshot is null)
            throw new InvalidOperationException(UnavailableReason ?? "CM3 知识快照未就绪。");
        return _snapshot;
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
