namespace ICD.Engine.AI;

/// <summary>Phase 2 本地大模型 / 向量召回适配器占位（Phase 1 默认关闭，禁止绕过规则与真实索引树）。</summary>
public interface IExternalSemanticAssistClient
{
    bool IsEnabled { get; }
}

public sealed class NullExternalSemanticAssistClient : IExternalSemanticAssistClient
{
    public bool IsEnabled => false;
}
