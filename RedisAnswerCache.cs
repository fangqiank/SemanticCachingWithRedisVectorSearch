using System.Runtime.InteropServices;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using NRedisStack;
using NRedisStack.RedisStackCommands;
using NRedisStack.Search;
using NRedisStack.Search.Literals.Enums;
using StackExchange.Redis;

namespace SemanticCachingWithRedisVectorSearch;

/// <summary>缓存配置（appsettings.json 的 Cache 节）。</summary>
public sealed class CacheOptions
{
    public string KeyPrefix { get; set; } = "answer:";
    /// <summary>嵌入向量维度，必须与嵌入模型输出一致：BAAI/bge-m3 = 1024，text-embedding-3-small = 1536。</summary>
    public int VectorDim { get; set; } = 1024;
    /// <summary>余弦距离阈值，超过则视为不相似、不返回缓存。</summary>
    public double MaxDistance { get; set; } = 0.25;
    /// <summary>缓存条目过期时间（自然淘汰陈旧答案）。</summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromDays(7);
}

/// <summary>
/// Redis 答案缓存：精确匹配（哈希 key）+ 语义匹配（向量 KNN）。
/// 每个 entry 是一个 HASH，多租户字段（tenant/revision/config）既参与精确 key 也参与向量索引过滤，
/// 保证绝不把 A 租户的答案返回给 B 租户。
/// </summary>
public sealed class RedisAnswerCache(
    IConnectionMultiplexer mux,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IOptions<CacheOptions> opts)
{
    private const string IndexName = "idx:answers";
    private readonly CacheOptions _opt = opts.Value;
    private IDatabase Db => mux.GetDatabase();

    /// <summary>启动时建向量索引（幂等）。</summary>
    public async Task EnsureIndexAsync()
    {
        var schema = new Schema()
            .AddTagField("tenant")
            .AddNumericField("revision")
            .AddTagField("config")
            .AddTextField("question")
            .AddVectorField("vector", Schema.VectorField.VectorAlgo.FLAT, new Dictionary<string, object>
            {
                ["TYPE"] = "FLOAT32",
                ["DIM"] = _opt.VectorDim,
                ["DISTANCE_METRIC"] = "COSINE"
            });

        try
        {
            await Db.FT().CreateAsync(IndexName,
                new FTCreateParams().On(IndexDataType.HASH).Prefix(_opt.KeyPrefix), schema);
        }
        catch (RedisServerException ex) when (ex.Message.Contains("already exists"))
        {
            // 幂等：索引已存在，跳过
        }
    }

    /// <summary>精确匹配：tenant+revision+config+问题 SHA256 组成 key，零模型开销。</summary>
    public async Task<CachedAnswer?> GetExactAsync(ChatRequest req, CancellationToken ct = default)
    {
        var entries = await Db.HashGetAllAsync(ExactKey(req));
        if (entries.Length == 0) return null;

        var dict = entries.ToDictionary(e => (string)e.Name!, e => e.Value);
        return new CachedAnswer(dict["question"].ToString(), dict["answer"].ToString(), 0);
    }

    /// <summary>
    /// 语义匹配：先过滤租户/版本/配置（pre-filter），再做 KNN 取最近 1 个邻居，
    /// 距离超过阈值视为不相似，返回 null 走下一层。
    /// 注意：tenant/config 值不能含 TAG 特殊字符（如逗号、大括号），demo 中为受控常量。
    /// </summary>
    public async Task<CachedAnswer?> SearchSemanticAsync(ChatRequest req, CancellationToken ct = default)
    {
        var vec = await EmbedAsync(req.Question, ct);

        // 多个过滤子句必须整体包一层括号，才能接 =>[KNN ...]（否则 RediSearch 语法错误）
        var query = new Query(
                $"((@tenant:{{{req.Scope.TenantId}}})" +
                $" (@revision:[{req.Scope.Revision} {req.Scope.Revision}])" +
                $" (@config:{{{req.Scope.ConfigHash}}}))" +
                $"=>[KNN 1 @vector $vec AS dist]")
            .AddParam("vec", vec)
            .SetSortBy("dist")
            .ReturnFields("question", "answer", "dist")
            .Dialect(2);

        var result = await Db.FT().SearchAsync(IndexName, query);
        if (result.Documents.Count == 0) return null;

        var doc = result.Documents[0];
        var dist = double.Parse(doc["dist"].ToString(), CultureInfo.InvariantCulture);
        if (dist > _opt.MaxDistance) return null;

        return new CachedAnswer(doc["question"].ToString(), doc["answer"].ToString(), dist);
    }

    /// <summary>回写缓存：存 HASH + 向量，并设置 TTL 自然淘汰。</summary>
    public async Task StoreAsync(ChatRequest req, string answer, CancellationToken ct = default)
    {
        var vec = await EmbedAsync(req.Question, ct);
        var key = ExactKey(req);

        await Db.HashSetAsync(key,
        [
            new HashEntry("question", req.Question),
            new HashEntry("answer", answer),
            new HashEntry("tenant", req.Scope.TenantId),
            new HashEntry("revision", req.Scope.Revision),
            new HashEntry("config", req.Scope.ConfigHash),
            new HashEntry("vector", vec)
        ]);
        await Db.KeyExpireAsync(key, _opt.Ttl);
    }

    private string ExactKey(ChatRequest req)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(req.Question)));
        return $"{_opt.KeyPrefix}{req.Scope.TenantId}:{req.Scope.Revision}:{req.Scope.ConfigHash}:{hash}";
    }

    private async Task<byte[]> EmbedAsync(string text, CancellationToken ct)
    {
        var embedding = await embedder.GenerateAsync([text], cancellationToken: ct);
        return MemoryMarshal.AsBytes(embedding[0].Vector.Span).ToArray();
    }
}
