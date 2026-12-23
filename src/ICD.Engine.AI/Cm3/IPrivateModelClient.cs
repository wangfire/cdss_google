using System.Text.Json;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.AI.Cm3;

/// <summary>私有大模型推理请求（严禁将病历原文输出到日志）。</summary>
public sealed record Cm3PrivateModelRequest(
    string SystemPrompt,
    string UserPrompt,
    bool RequireJsonObject = true,
    double Temperature = 0.0,
    string? JsonSchemaName = null,
    JsonElement? JsonSchema = null);

/// <summary>私有大模型推理响应（仅记录结构化元数据与脱敏错误类别）。</summary>
public sealed record Cm3PrivateModelResponse(
    bool Success,
    string? Content,
    Cm3DegradeReason? FailureReason = null,
    string? ErrorCategory = null,
    int PromptTokens = 0,
    int CompletionTokens = 0,
    long ElapsedMs = 0);

/// <summary>本地/院内私有模型客户端抽象（V1.0 §8.1）。</summary>
public interface IPrivateModelClient
{
    bool IsEnabled { get; }
    string ModelName { get; }
    Task<Cm3PrivateModelResponse> CompleteAsync(Cm3PrivateModelRequest request, CancellationToken ct = default);
}
