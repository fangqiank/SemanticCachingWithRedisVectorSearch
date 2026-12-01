using Microsoft.Extensions.AI;
using OpenAI;
using StackExchange.Redis;
using SemanticCachingWithRedisVectorSearch;

var builder = WebApplication.CreateBuilder(args);

// Redis（必须带 RediSearch 模块：docker compose up 启动 redis-stack）
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    ConnectionMultiplexer.Connect(
        builder.Configuration.GetConnectionString("Redis") ?? "localhost:6379"));
builder.Services.Configure<CacheOptions>(builder.Configuration.GetSection("Cache"));

// Chat：DeepSeek（OpenAI 兼容端点）。API key 用 user-secrets 配置，不要写进 appsettings
var deepseek = new OpenAIClient(
    new System.ClientModel.ApiKeyCredential(builder.Configuration["DeepSeek:ApiKey"]
        ?? throw new InvalidOperationException("缺少 DeepSeek:ApiKey（用 dotnet user-secrets 设置）")),
    new OpenAIClientOptions
    {
        Endpoint = new Uri(builder.Configuration["DeepSeek:Endpoint"] ?? "https://api.deepseek.com")
    });
// UseFunctionInvocation：让工具调用（get_support_policy）被自动执行并回传给模型继续作答
builder.Services.AddChatClient(deepseek
    .GetChatClient(builder.Configuration["DeepSeek:Model"] ?? "deepseek-chat")
    .AsIChatClient())
    .UseFunctionInvocation();

// Embedding：智谱 embedding-3（2048 维，OpenAI 兼容端点）
var zhipu = new OpenAIClient(
    new System.ClientModel.ApiKeyCredential(builder.Configuration["Embedding:ApiKey"]
        ?? throw new InvalidOperationException("缺少 Embedding:ApiKey（用 dotnet user-secrets 设置）")),
    new OpenAIClientOptions
    {
        Endpoint = new Uri(builder.Configuration["Embedding:Endpoint"] ?? "https://open.bigmodel.cn/api/paas/v4")
    });
builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(zhipu
    .GetEmbeddingClient(builder.Configuration["Embedding:Model"] ?? "embedding-3")
    .AsIEmbeddingGenerator());

// 业务组件
builder.Services.AddSingleton<TenantPolicyStore>();
builder.Services.AddSingleton<RedisAnswerCache>();
builder.Services.AddSingleton<SupportAgent>();
builder.Services.AddSingleton<SameQuestionChecker>();
builder.Services.AddSingleton<ChatService>();

var app = builder.Build();

// 启动时建向量索引（幂等）
try
{
    await app.Services.GetRequiredService<RedisAnswerCache>().EnsureIndexAsync();
    Console.WriteLine("Redis 向量索引已就绪。");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Redis 索引创建失败（redis-stack 容器是否已启动？）：{ex.Message}");
    throw;
}

app.MapPost("/chat", async (ChatRequest req, ChatService chat, CancellationToken ct)
    => Results.Ok(await chat.ReplyAsync(req, ct)));

app.Run();
