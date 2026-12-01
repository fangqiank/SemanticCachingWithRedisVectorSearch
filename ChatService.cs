using Microsoft.Extensions.AI;

namespace SemanticCachingWithRedisVectorSearch;

/// <summary>
/// 四级降级链的核心业务逻辑（视频省略了 Agent Playbooks 层，保留三级）：
/// 1) 精确缓存 → 2) 语义缓存 + 同问题校验 → 3) LLM 兜底（可复用则回写缓存）。
/// </summary>
public sealed class ChatService(
    RedisAnswerCache cache,
    SameQuestionChecker sameQuestion,
    SupportAgent agent,
    ILogger<ChatService> log)
{
    public async Task<ChatResponse> ReplyAsync(ChatRequest req, CancellationToken ct)
    {
        // 1) 精确命中：问题哈希完全一致，零模型开销
        if (await cache.GetExactAsync(req, ct) is { } exact)
        {
            log.LogInformation("EXACT hit: {Question}", req.Question);
            return new ChatResponse(exact.Answer, "exact");
        }

        // 2) 语义命中：向量 KNN 找到相似问题后，必须再确认是"同一个问题"，
        //    防止 rows/columns 这种语义相近但答案不同的问题误命中（视频演示的关键陷阱）
        //    语义层失败（如 embedding 服务不可用）静默降级，不能让整个请求失败
        CachedAnswer? candidate = null;
        try
        {
            candidate = await cache.SearchSemanticAsync(req, ct);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "语义检索失败，跳过该层");
        }

        if (candidate is { })
        {
            var same = await sameQuestion.IsSameAsync(req.Question, candidate.Question, ct);
            log.LogInformation("SEMANTIC hit dist={Dist:F3} sameQuestion={Same}", candidate.Distance, same);
            if (same)
                return new ChatResponse(candidate.Answer, "semantic", candidate.Distance);
        }

        // 3) 兜底：LLM + tool calling 取租户策略；答案可复用则回写缓存
        var answer = await agent.AskAsync(req, ct);
        if (answer.Reusable)
        {
            try
            {
                await cache.StoreAsync(req, answer.Text, ct);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "缓存回写失败，答案不缓存");
            }
        }

        return new ChatResponse(answer.Text, "llm", null, answer.Tokens);
    }
}

/// <summary>
/// Yes/No 同问题校验：用一次廉价的 LLM 调用判断两个问题能否用同一个答案满足。
/// 只需少量 token（视频中约 90），换来的是语义缓存的正确性。
/// </summary>
public sealed class SameQuestionChecker(IChatClient llm)
{
    private static readonly ChatMessage System = new(ChatRole.System,
        "给定两个用户问题 A 和 B，判断它们是否可以由同一个答案满足（语义与意图相同）。" +
        "只回答 yes 或 no，不要任何解释。");

    public async Task<bool> IsSameAsync(string a, string b, CancellationToken ct = default)
    {
        var resp = await llm.GetResponseAsync(
        [
            System,
            new ChatMessage(ChatRole.User, $"问题A：{a}\n问题B：{b}")
        ], new ChatOptions { Temperature = 0, MaxOutputTokens = 4 }, ct);

        return resp.Text.TrimStart().StartsWith("yes", StringComparison.OrdinalIgnoreCase);
    }
}
