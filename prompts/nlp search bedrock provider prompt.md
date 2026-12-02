Add Amazon Bedrock as a second provider for NLP search-term rewriting, switched by a feature flag.

Context
- NLP search-term rewriting already exists (see "nlp search term rewriting prompt.md" and the NLP
  section of CLAUDE.md). AnthropicSearchTermRewriter (common) calls claude-haiku-4-5 on the Claude API
  with structured output, behind the enable-nlp-search flag, and only api ever sets
  SolrSearchQuery.RewriteTerm.
- This change runs the same model, Claude Haiku 4.5, through Amazon Bedrock instead, with a flag to
  flip between the two at runtime so latency, cost and rewrite quality can be compared.

Facts already verified (checked 2026-11-12; don't re-derive, but re-check if a build or call disagrees)
- On Bedrock, Haiku 4.5 is served only by the bedrock-runtime (InvokeModel) endpoint, not by the
  bedrock-mantle Messages endpoint. Use AnthropicBedrockClient from the Anthropic.Bedrock NuGet package,
  not AnthropicBedrockMantleClient.
- AnthropicBedrockClient derives from AnthropicClient (so it is an IAnthropicClient) and takes an
  IAnthropicBedrockCredentials: AnthropicBedrockApiTokenCredentials { BearerToken, Region } or
  AnthropicBedrockPrivateKeyCredentials { ApiAccessKey, ApiSecret, SessionToken, Region }.
  .WithOptions(o => o with { MaxRetries = 0, Timeout = ... }) works on it.
- The model ID must be an inference profile: global.anthropic.claude-haiku-4-5-20251001-v1:0 (us. and
  eu. prefixes also exist). The bare anthropic.claude-haiku-4-5-20251001-v1:0 returns a 400
  ("on-demand throughput isn't supported").
- SDK pin: Anthropic C# SDK 13.x sends API version 2026-10-21, which Bedrock rejects for models
  numbered 4.6 or lower. Use Anthropic.Bedrock 0.14.1 (the last 0.x) and keep Anthropic below 13.
  0.14.1 requires Anthropic >= 12.59.0, so move Anthropic from 12.52.0 to [12.60.0,13.0.0) in
  mytravels.common.csproj. This also holds back messaging's image description; record the constraint
  in CLAUDE.md so nobody bumps to 13 while Bedrock Haiku 4.5 is in use.
- The Bedrock docs list structured outputs as supported on this endpoint, but nothing in this repo
  has exercised it yet.

Requirements
1. New Flagsmith flag enable-bedrock-nlp-search, default false, evaluated in api only. It matters only
   while enable-nlp-search is on:
   - nlp off -> raw term
   - nlp on, bedrock off -> Claude API (today's behaviour)
   - nlp on, bedrock on -> Bedrock
2. Carry the choice as data, not as a second DI registration: a SearchTermRewriteProvider enum
   (Anthropic, Bedrock) in contract, a RewriteProvider property on SolrSearchQuery set by
   PointOfInterestController, passed through ISearchTermRewriter.RewriteAsync. mcp and messaging keep
   their registrations unchanged and never set it.
3. The rewriter holds one IAnthropicClient per configured provider and a model ID per provider.
   Everything else stays identical for both, since it is the same model: system prompt, output schema,
   tag vocabulary, word-count skip, 2 s budget, sanitising and the SOLR query shape.
4. No cross-provider fallback. Bedrock selected but unconfigured -> outcome not_configured. Any Bedrock
   failure, refusal or timeout -> raw term, exactly like the Claude API path. A second call cannot fit
   in the budget, and a silent fallback would spoil the comparison.
5. Include the provider in the rewrite cache key, so flipping the flag doesn't serve the other
   provider's cached answer for 5 minutes.
6. Telemetry: add search.rewrite.provider to the search.rewrite span, and the provider to both the
   rewrite log line and SolrSearchService's "SOLR search ..." eval log line, so the providers can be
   compared from logs alone.
7. Config on api only: BedrockApiKey (secret; a Bedrock API key used as the bearer token), BedrockRegion
   (default us-east-1), BedrockModel (default global.anthropic.claude-haiku-4-5-20251001-v1:0). An empty
   or placeholder key means not configured, same as AnthropicApiKey.

Wiring (per CLAUDE.md)
- Seed enable-bedrock-nlp-search (default off) with its own get_or_create next to the enable-nlp-search
  one, in every flagsmith-seed step/Job: Compose 0-2 and the seed Jobs 3-6.
- Bedrock config on api: Compose env in 1-2, every .env.example that carries ANTHROPIC_API_KEY, inline
  on the stage 0 runbook's dotnet run line, and in stages 3-6 an optional: true api-secret key plus
  direct BedrockRegion/BedrockModel env values. Stage 3's runbook patches the key into the live
  api-secret from .env (as it already does for AnthropicApiKey); stages 4-6 build api-secret from .env.
- Runbooks 0-6: add the flag to the flag lists and to the seed-check `want` sets, noting it is off by
  default.
- Update CLAUDE.md (NLP section, flag list, SDK pin) once the change is in.

Decisions (edit before running)
- Image tags: api:v1.0.15, messaging:v1.0.18 and mcp:v1.0.4 were unpublished on 2026-11-12. If
  docker manifest inspect still says so, ship this under the same tags; otherwise bump api, messaging
  and mcp in lockstep everywhere CLAUDE.md lists.
- Auth: Bedrock API key (bearer token) only. IAM access keys are not wired.

Verification
- dotnet build src/mytravels.sln must pass. TreatWarningsAsErrors turns NuGet audit warnings into
  restore failures, so watch the new transitive AWSSDK.* packages.
- With a real Bedrock key and both flags on, run one search of 3+ words and confirm the log shows
  outcome rewritten with provider bedrock. If Bedrock rejects output_config.format for Haiku 4.5, stop
  and propose a tool-use alternative rather than switching to it silently.

Before coding, list the files you'll touch and confirm the Decisions above.
