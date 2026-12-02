# Vector search for POIs (BGE-M3 + SOLR dense vectors)

Read `CLAUDE.md` (especially the SOLR, NLP search-term rewriting and Flagsmith sections) and the relevant parts of `SPEC.md` before starting.

## Goal

Add semantic search over Points of Interest. Each SOLR document gets one dense vector per indexed text field, generated with **BGE-M3** (1024-dim dense output). A new Flagsmith flag, `enable-vector-search`, decides whether a search term is embedded and matched with kNN instead of the current edismax keyword query.

## Work in two phases

**Phase 1: plan, then stop for my approval.** Write a short design covering the points below and wait for me before writing code.

**Phase 2: implement** the approved plan across code, all stages, flags, image tags and runbooks.

## Decisions already made

1. **Vectors per field.** Add three `DenseVectorField` fields, `address_vector`, `tags_vector` and `description_vector` (1024 dims, cosine). Embed `formatted_address`, the joined tag names and `description` separately. A field with empty text gets no vector. This matters because address, tags and description arrive asynchronously and are empty at creation. Add the field type and fields through the existing `Fields` array / `SolrIndexService.EnsureSchemaAsync`, not a configset.
2. **Pure vector retrieval when the flag is on.** No hybrid fusion with edismax. Match the query vector against all three vector fields and combine the scores with weights that mirror today's `qf` boosts (address 5, tags 3, description 1). The plan must show the exact SOLR query shape, and the text must travel in params, never spliced into query syntax.
3. **Similarity cutoff per field, not plain kNN.** Use `{!vectorSimilarity f=<field> minReturn=<threshold>}` for each vector field (no `{!knn}`), combined under `{!bool should=...}` with the 5/3/1 boosts. A field contributes to a document only if its cosine similarity is at least that field's threshold. This needs **Solr 9.6+**: confirm the version first, and if it is older, say so in the plan and propose the upgrade (image tag in every stage) rather than silently falling back to `{!knn}`.
   - **Thresholds are app settings**, one per field (e.g. `VectorSearch__MinSimilarity__Address`, `__Tags`, `__Description`), on both `api` and `mcp`. Wire them like other env config: Compose env (stages 1, 2), inline on the stage 0 runbook's `dotnet run` lines, and Deployment env in stages 3-6. Changing a threshold means a restart, which is accepted.
   - **An empty result is a valid result.** If the cutoff removes every hit, return no POIs. No keyword fallback and no relaxed retry. (This differs from the embedder-failure fallback in decision 5, which still applies.)
   - **`Rows` (default 100) stays as the cap** on what passes the cutoff. Same paging contract as today.
   - **Calibrate the thresholds from real data.** Ship conservative defaults (low enough that obviously relevant hits survive), then include a calibration step in the plan: run a set of sample queries (good matches, near misses and nonsense) against the indexed library and log the per-field similarity scores of the top hits. From that, propose a per-field value, and record the method and chosen values in `SPEC.md` so they can be re-run after the library grows.
4. **Compose with `enable-nlp-search`.** With both flags on, rewrite first, then embed `location` against `address_vector` only and `keywords` against `tags_vector` + `description_vector`. Without a rewrite (flag off, or the rewriter returns null), embed the raw term against all three.
5. **Query-time failures never fail a search.** Same contract as `AnthropicSearchTermRewriter`: an overall time budget, a Warning log, and a fallback to the current edismax search. Caller cancellation is rethrown.
6. **Index-time failures rethrow.** If embedding fails in `messaging`, rethrow so `MessageSubscriberBase<T>` retries and dead-letters to `index-solr-failed` (and the reindex path behaves the same). Documents are never written without the vectors their text implies.
7. **Consumers: `api` `/search` and `mcp` `search_pointofinterest`.** Not the `*:*` list endpoint. Wire `mcp` to Flagsmith with the same OpenFeature provider `api` uses, so both follow `enable-vector-search`. This intentionally breaks the "mcp has no Flagsmith" precedent, so update `CLAUDE.md` accordingly.
8. **Flag default: off.** Seed it in `flagsmith-seed` with its own `get_or_create` after the seed loop, like `enable-nlp-search`.

## Open question for the plan: where BGE-M3 runs

Compare these and recommend one, with image size, RAM/CPU on a k3d node, cold-start time, latency per embedding, arm64 + amd64 support and .NET client effort:

- a self-hosted HTTP embedding server (e.g. Hugging Face Text Embeddings Inference, Infinity, Ollama) added as a new backing service,
- in-process ONNX (`Microsoft.ML.OnnxRuntime`) inside `api`, `mcp` and `messaging`,
- a hosted embeddings API (say whether BGE-M3 is actually offered, and what secret it adds).

Whatever is chosen sits behind one interface (e.g. `IEmbeddingService` in `mytravels.common`). If it is a backing service, it must be wired into **every** stage 0-6 per `CLAUDE.md` (use `solr`/`flagsmith` as the worked examples).

## The plan must also cover

- The SOLR version in use and confirmation that 1024 dims is within its `DenseVectorField` limit.
- Backfill: existing documents have no vectors, so `POST /api/pointofinterest/reindex` must populate them. Say how to run it in each stage's runbook.
- Embedding cost per upload: `index-solr` fires three times per upload. Say whether to re-embed every time or skip fields whose text hasn't changed.
- The search eval log (`SolrSearchExecuted`, EventId 1001): add strategy values for vector searches (e.g. `vector`, `vector-rewritten`, `vector-fallback`), log the vector fields queried, the thresholds in effect, and enough score detail on the top hits (per field if SOLR can return it, e.g. via `fl` pseudo-fields) to support calibration. A zero-hit vector search must be clearly visible in this line. Never log the vectors themselves.
- Telemetry: an `embedding` span alongside `search.rewrite`.
- Image tags: which of `api`, `messaging`, `mcp` and `migrations` need bumps, and every file the lockstep bump touches (see `CLAUDE.md`). Remind me that bumped tags still need building on both architectures and merging.
- Runbook changes for every stage, plus `SPEC.md` and `CLAUDE.md` updates.

## Constraints

- .NET 10 package line, `TreatWarningsAsErrors` (NuGet audit warnings fail the build).
- Don't touch `bin/`, `obj/` or `Migrations/`.
- No automated tests exist. Verify with `dotnet build src/mytravels.sln` and `npm run build` in `src/web` if web changes.
- No em dashes in any text you write.
