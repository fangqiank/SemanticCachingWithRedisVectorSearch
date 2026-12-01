using System.Text.Json;
using Microsoft.Extensions.AI;

namespace SemanticCachingWithRedisVectorSearch;

/// <summary>LLM 兜底结果。Reusable：答案是否值得缓存复用。</summary>
public sealed record AgentAnswer(string Text, bool Reusable, long Tokens);

/// <summary>租户支持策略（demo 用内存假数据；生产环境来自数据库/配置中心）。</summary>
public sealed record TenantPolicy(int MaxExportRows, int LogRetentionDays, string ApiKeyRotationPolicy)
{
    public string ToJson() => JsonSerializer.Serialize(this);
}

public sealed class TenantPolicyStore
{
    private static readonly Dictionary<string, TenantPolicy> Policies = new()
    {
        // revision 变化代表租户策略更新，旧缓存因此整体失效
        ["acme"] = new(10_000, 30, "每 90 天轮换一次 API key"),
        ["globex"] = new(5_000, 90, "每 180 天轮换一次 API key")
    };

    public TenantPolicy Get(Scope scope) =>
        Policies.TryGetValue(scope.TenantId, out var policy)
            ? policy
            : new TenantPolicy(1_000, 7, "请联系管理员");
}

/// <summary>
/// LLM 兜底 Agent：模型不能直连数据库，只能通过注册的工具（get_support_policy）取数据。
/// 使用 Ollama 本地模型（qwen3:4b），对齐视频中的设计。
/// </summary>
public sealed class SupportAgent(IChatClient llm, TenantPolicyStore policies)
{
    public async Task<AgentAnswer> AskAsync(ChatRequest req, CancellationToken ct = default)
    {
        var policy = policies.Get(req.Scope);

        var options = new ChatOptions
        {
            Temperature = 0,
            Tools =
            [
                AIFunctionFactory.Create(
                    () => policy.ToJson(),
                    "get_support_policy",
                    "获取当前租户的支持策略：导出行数上限、日志保留天数、API key 轮换规则")
            ]
        };

        var resp = await llm.GetResponseAsync(
        [
            new ChatMessage(ChatRole.System,
                "你是客服助手。回答前必须先调用 get_support_policy 工具获取租户策略，基于工具返回的数据作答，不要编造。" +
                "如果策略中没有相关信息，在回复中包含\"无法回答\"。"),
            new ChatMessage(ChatRole.User, req.Question)
        ], options, ct);

        // ponytail: 可复用判定用启发式（非拒答且内容具体），生产环境可换成分级评估
        var reusable = !resp.Text.Contains("无法回答") && resp.Text.Length > 40;

        return new AgentAnswer(resp.Text, reusable, resp.Usage?.TotalTokenCount ?? 0);
    }
}
