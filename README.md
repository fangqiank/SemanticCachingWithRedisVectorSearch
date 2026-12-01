# SemanticCachingWithRedisVectorSearch

用 Redis 把 AI 应答的 token 开销降下来：一个 .NET 10 演示项目，实现「精确缓存 → 语义缓存 + Yes/No 同问题校验 → LLM 兜底」三级降级链。

![架构图](SemanticCachingWithRedisVectorSearch-architecture.svg)

> 架构图中的流动动画为 CSS 描边，GitHub 静态渲染；在浏览器打开 `.svg` 文件可见动画。

## 工作原理

用户提问进入 `ChatService` 后按成本从低到高依次尝试，命中即返回：

| 层级 | 手段 | 成本 | 说明 |
|------|------|------|------|
| 1 | 精确缓存 | 0 token | `SHA256(question)` + 租户/版本组成 Redis key，完全相同的问题直接返回 |
| 2 | 语义缓存 | 仅一次 embedding | 问题经 bge-m3 向量化，多租户 pre-filter 后 KNN(1)；余弦距离 ≤ 0.25 的候选还要过一次 **Yes/No 同问题校验**，防止「行数/列数」这类语义相近但答案不同的问题误命中 |
| 3 | LLM 兜底 | ~820 token | DeepSeek `deepseek-chat` + tool calling（`get_support_policy` 取租户策略）；判定为可复用的答案回写缓存 |

**多租户隔离**：tenant（TAG）、revision（NUMERIC）、config（TAG）同时参与精确 key 和向量索引过滤，租户之间缓存绝不串用；revision 变更即旧缓存整体失效，TTL 7 天兜底陈旧数据。

**实测数据**（DeepSeek + SiliconFlow bge-m3 + redis-stack）：

| 场景 | source | token |
|------|--------|-------|
| 冷启动「最多能导出多少行？」 | `llm` | 812 |
| 重复同一问题 | `exact` | 0 |
| 同义改写「一次导出的行数上限是多少？」 | `semantic`（distance = 0.082） | 0 |
| 「一次最多能导出多少列？」（语义相近、答案不同） | 被 Yes/No 校验拦截 → `llm` | 825 |
| 换租户问同样问题 | `llm`，返回该租户自己的策略 | 810 |

## 快速开始

依赖：.NET 10 SDK、Docker。

```bash
# 1. 启动 Redis Stack（带 RediSearch 向量搜索）
docker compose up -d

# 2. 配置 API key（appsettings.json 填入，或用环境变量 / user-secrets）
#    DeepSeek:ApiKey   https://platform.deepseek.com
#    Embedding:ApiKey  https://cloud.siliconflow.cn （BAAI/bge-m3，免费额度）

# 3. 启动
dotnet run

# 4. 验证
curl -s localhost:5000/chat -H "content-type: application/json" \
  -d '{"question":"最多能导出多少行？","scope":{"tenantId":"acme","revision":1,"configHash":"v1"}}'
```

`test/` 目录下有五个场景的请求体文件，可依次发送观察 `source` 字段从 `llm → exact → semantic` 的变化。

## 项目结构

```
├── Program.cs                  装配：Redis、DeepSeek chat、SiliconFlow embedding、/chat 端点
├── Models.cs                   Scope / ChatRequest / ChatResponse
├── ChatService.cs              三级降级链 + SameQuestionChecker（Yes/No 校验）
├── RedisAnswerCache.cs         精确匹配（哈希 key）+ 语义匹配（FT.CREATE / KNN pre-filter）+ TTL 回写
├── SupportAgent.cs             LLM 兜底（tool calling）+ 内存租户策略
├── docker-compose.yml          redis-stack（6379 + RedisInsight 8001）
└── test/                       五个测试场景的请求体
```

## 注意事项

- 本地 Redis 必须用 **redis-stack** 镜像（自带 RediSearch），普通 `redis:7` 没有向量搜索。
- `Cache:VectorDim` 必须与嵌入模型输出维度一致（bge-m3 = 1024）。
- RediSearch hybrid query 中**多个过滤子句必须整体包一层括号**才能接 `=>[KNN ...]`，单个过滤器时不报错、多个时报语法错误。
- `appsettings.Development.json`（含真实 key）已进 `.gitignore`，不要提交。
