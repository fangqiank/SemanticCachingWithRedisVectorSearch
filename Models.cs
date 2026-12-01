namespace SemanticCachingWithRedisVectorSearch;

/// <summary>
/// 多租户隔离作用域：租户 ID + 策略版本 + 配置哈希。
/// revision 一旦变化，旧缓存 key 和向量过滤都自然失效（对应视频中的 tenant/revision/config 过滤）。
/// </summary>
public sealed record Scope(string TenantId, long Revision, string ConfigHash = "v1");

public sealed record ChatRequest(string Question, Scope Scope);

/// <summary>Source：exact（精确命中）| semantic（语义命中）| llm（LLM 兜底）。Distance：余弦距离，越小越相似。</summary>
public sealed record ChatResponse(string Answer, string Source, double? Distance = null, long TokensUsed = 0);

/// <summary>缓存内部使用的答案记录。</summary>
public sealed record CachedAnswer(string Question, string Answer, double Distance);
