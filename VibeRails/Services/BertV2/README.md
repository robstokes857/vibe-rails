# Shared local search (VIBE-55)

`~/.vibe_rails/search.db` is the normal per-user search component in every build, including
Debug and stdio MCP. `state.db` remains authoritative for captured inputs, sessions and file
changes; `board.db` remains authoritative for cards. Search queries, ranking, snippets and
filter metadata use only the derived search database. `BoardSearchService` is shared by the
dashboard, link candidates, `search_board_cards` and card discovery in `search_history`.
After ranking, the dashboard reads lane tile summaries and current ownership for its bounded
set of hits from `board.db`. Indexed snippets and ranking remain independent of that presentation.

The existing root-only `BertEmbeddingBackfillJob` sweeps every source corpus and then runs bounded
inference rounds, subject to the resource-pressure policy below. An idle root ticks every five
minutes; each corpus's durable completion time suppresses duplicate sweeps across roots for five
minutes. While a sweep or an inference backlog is unfinished the job follows up after five seconds
(VB-2GUR8-187: the earlier five-second cadence re-upserted the whole corpus around the clock in
every root). `SearchIndexMaintenanceJob` repairs derived indexes every fifteen minutes. Its strict
FTS integrity check, which re-tokenizes every source under search.db's writer lock, runs only after
the index changed (FTS5's structure record differs), at most every six hours, and otherwise once a
day, per process; the vector repair takes the writer lock only when a read probe finds work
(VIBE-322). There is no new scheduler, daemon or OS role. Each round gives Board, input and ended-session work a turn.
Ingestion does not require the model; query embedding and background model construction are lazy
so keyword search survives missing model files or native ONNX dependencies. The singleton owner
releases the native model after two minutes without inference, including in stdio MCP processes;
the next semantic query loads it again. Inference and disposal share a lock.

Resource pressure is machine-wide (VIBE-172). `SystemResourceService` samples whole-machine CPU
(`GetSystemTimes` on Windows, `/proc/stat` on Linux) and, on Windows, the time since the last user
input (`GetLastInputInfo`). Low and Med `JobBase` jobs defer while system CPU is above 85%, or while
this process's own CPU is above 70% where no machine figure exists (macOS). One CPU-pressure
episode defers a job for at most 30 minutes; after that the job runs at its normal cadence until a
tick sees the machine below the threshold. Memory pressure defers without a cap, as before. Terminal
tab children keep process-only sampling. The backfill job opts out of the shared CPU deferral, because
its own gate is its CPU policy and stacking the two delayed every batch. Before each batch the
backfill job counts the pending sources and chunks (`CountPendingWork`, which reads only the work
indexes). A backlog of up to 500 items runs immediately, so a new card or comment is searchable right
away. A larger one, such as a first start or a `SearchIndexVersions` bump of about 18K chunks, waits
for an idle machine. Idle means everything except this process has used under 25% CPU for two
minutes and, where reported, nobody has touched the keyboard or mouse for two minutes. The backlog
starts anyway 30 minutes after it was first seen (`SearchBackfillGate`). While it waits, the job
rechecks every 30 seconds and runs only the source sweep, without chunking or inference, so keyword
search keeps finding new work. Neither those rechecks nor the five-second follow-up batches repeat
a full sweep, because each corpus's five-minute completion time already suppresses it.

SQLite's vector extension is loaded by absolute path beside the executable in published
installs (`vec0.dll`, `vec0.dylib` or `vec0.so`). Development builds also support
`runtimes/<process-rid>/native/`; resolution uses the process architecture, including an x64
process running on an ARM Mac. The system loader is a final fallback when neither bundled
layout contains the library. Linux/macOS release verification runs the NativeAOT
`tools/sqlite-vec-smoke` harness against the extracted archive's libraries from a different
working directory, creating and reopening only disposable search storage.

`ISearchIndexStore` owns full source text, FTS5, typed result metadata, sqlite-vec chunks,
reconciliation cursors, expiring claims, progress, failures and retry deadlines. Board source
access remains behind `IBoardStore`. Bounded ID pages sweep each source corpus independently;
`SearchDocumentPresence` marks seen documents in narrow rows and removes deleted source documents
when that sweep finishes. Unchanged document metadata, including session chunk counts, is not rewritten.
Generated Board launch envelopes and Automation `vb --job-run` commands are excluded by
`InputEtlFilter` from both individual input documents and session aggregates. Canonical captured
inputs remain untouched; an ordinary successful sweep removes obsolete derived entries.
VIBE-257 closed the gaps VIBE-254 left: Automation launch lines whose arguments are base64
PowerShell literals (VIBE-153), so `--job-run` is visible only after decoding; script runs
(`--run-python-script`); Automation prompts from older builds that start with the card header;
and card discussion bootstraps, which keep only the question the user typed into them. On a copy
of a real index, one sweep by a filtering build retired 669 of 2,858 input documents (2,083 of
4,511 input chunks) and 583 of 1,278 session aggregates, and re-chunked 131 mixed sessions.
`SearchRetrievalBenchmarkTests.PersonalSnapshotSweepRetiresGeneratedLaunchInputs` repeats that
check against any snapshot; it never opens the live `search.db`.

One reconciliation call sweeps each due corpus from its cursor to its end with one write transaction
per page, yielding after ten seconds on a very large corpus; the durable cursor resumes after a
restart or an interrupted call, regardless of the completion cooldown. `SearchSweepProgress` holds
the presence cursor and a unique sweep token, tied to the shared `SearchCheckpoints.Epoch` and lease.
The legacy checkpoint cursor stays empty during a presence sweep, so an older process taking over
starts from the beginning and safely applies its own `SeenEpoch` deletion rule. An older process's
page or completion changes the shared cursor or epoch; a newer process then discards its private
progress and starts a new presence sweep. The additive `shared-search/2` migration creates only
these two tables in `search.db`, without backfilling or changing canonical storage. Repeated sweeps
detect older/concurrent writers without relying on timestamps or in-process notifications. Queries
never advance these cursors, claim work, write vectors or consult canonical history metadata.

A scheduled sweep skips a corpus whose sources have not changed (VIBE-327). Before reading a page,
the claim reads a source fingerprint: the Board change stamp for cards; for history, the count and
largest id of `UserInputs` and `InputFileChanges` (both AUTOINCREMENT, so any insert, delete or
file-change replacement moves them) plus the `Sessions` count, restricted to ended sessions for the
session corpus, so a prompt in a running session leaves ended-session documents alone. Every
fingerprint includes the build's informational version. `SearchSourceFingerprints` (additive
`shared-search/3`) keeps the fingerprint the sweep in progress started from and the one the last
completed sweep started from, with that sweep's epoch. A due corpus is skipped when the current
fingerprint equals the completed one, that sweep's epoch is still current (an older process's sweep
records none and moves the epoch, so a full sweep follows it), and it finished within the 24-hour
backstop. A skip is recorded as `CheckedUtc`, so the comparison waits out the interval again. Calls
without an interval (tests, explicit rebuilds) always sweep. Measured on a real index, an unchanged
corpus now costs a few index reads instead of 2.5 to 4 seconds of rereading, rehashing and presence
writes every five to ten minutes.

The Board sweep no longer reads file candidates for every card. Reading them parses each linked
commit snapshot in full (679 MB on a real board, 1.7 s a sweep). `BoardSearchDocument.CandidateKey`
hashes the card's linked commits that have a snapshot, from the commit rows and the snapshot primary
key only; links and snapshots are insert-only, so an unchanged key reuses the indexed candidates and
only a card whose commits changed is read again. History pages read their file changes, and session
pages their inputs, in one query per page instead of one per document.

Full titles, descriptions, visible Comments/retained notes and all retained handoffs are separate
sources. History rows and deleted/hidden discussion are excluded. WordPiece chunks use the
same uncased vocabulary/normalization as inference, a 192-token retrieval target inside the actual 512-token model
window, up to 32 tokens of title context and about 24 tokens of overlap. Sentence boundaries
are preferred; dense code and surrogate pairs retain full character coverage. Full sources also
remain in FTS/literal matching so identifiers and phrases can span semantic chunk boundaries.

Each source stores its owning document, source identity and content hash. Chunks retain source
identity, order, text/hash and model version. Changing text atomically removes its old chunks
before replacement inference. A hash-and-claim check rejects completions for superseded work.
Claims expire after two minutes and renew every 15 seconds during inference. Model work and
tokenization happen outside SQLite transactions. Failure retries use bounded exponential delay;
shutdown and interrupted ingestion can replay unchanged work safely. Native sqlite-vec distance
evaluation and SQL grouping return one best chunk per document; project/exclusion eligibility
is applied before ranking or limits. Board ranking retains exact identity precedence and the
bounded 10% current-project preference.

An unavailable history database or incomplete source schema records a retryable reconciliation
failure and retains the existing search documents. It is never treated as an empty corpus.
Vector repair removes at most 256 missing/orphan entries per pass to bound writer commits.
Expected orphan-vector pruning after text replacement is maintenance, not a corruption warning.

All release platforms use the checked-in `model.onnx.gz`; the duplicate ZIP is retired. The search
re-ranker follows the same path (see "Shipping the re-ranker" below).
Installers compare the installed model/vocabulary to the packaged assets and replace changed
bytes. The Windows setup embeds SHA-256 comparisons; script installers stage model extraction
before replacement. Successful installation removes only the known gzip/ZIP/Brotli model
archives. The pinned manual download scripts verify both compressed and extracted model hashes.

The database is populated automatically from canonical sources. Legacy Board JSON caches,
standalone vector files and state search tables/columns remain stored but are no longer the
current application's retrieval/work stores. Legacy vectors have no compatible content/model
receipt, so new chunks are rebuilt instead of trusting them. The additive nullable
`UserInputs.SearchComponent` marker lets current captures avoid the old pending queue while
older inserts retain their existing trigger behavior. No old row is backfilled or rewritten;
startup no longer drains the retired state index. Only the derived search component is repaired.

The existing Vibe AI status UI displays document/chunk counts, completed embeddings, pending
sources and failure/retry information. No MCP tool, indexing-status field or readiness message
was added to search responses. Eventual consistency means new content appears after ingestion
and gains semantic coverage after background inference. Follow-up tools still read canonical
cards or explicitly requested captured documents.

Coverage: `SharedSearchIndexTests`, `SearchRetrievalBenchmarkTests`, `BoardSearchTests`,
`BoardRecallTests`, history retrieval tests, schema snapshots and previous-release compatibility
fixtures. All database fixtures are disposable; application debugging uses the normal databases.

## Re-ranking (VIBE-257)

`search_board_cards`, `search_history` card discovery, and the fused group of `search_history` and
`/api/v1/search` can rescore their top 30 hybrid candidates with a local cross-encoder
(`ISearchReranker`). The cross-encoder reads the query and each candidate's matched text together.
`SearchReranking.Apply` reorders only that pool, keeps exact card identities first, and preserves
the bounded 10% current-repository preference by scaling the relevance probability. Any failure
keeps the hybrid order. Search-as-you-type and link pickers do not re-rank.
The model lives in `models/reranker/` (`model.onnx` and `vocab.txt`; `CrossEncoderReranker` also reads
XLM-R and DeBERTa-v3 SentencePiece files for comparisons). `IdleSearchReranker` loads it on first
use and releases it after two idle minutes, like the embedder. While no model is installed,
`IsAvailable` is false and search runs exactly as before, with the same pool sizes. The measured
choice is ms-marco TinyBERT-L2-v2: MRR@10 0.59 → 0.82 on a fixed personal query set, scored in
the order the tools return results, about +80 ms on a 930 ms search, 17.6 MB. Larger re-rankers, including bge-reranker-base, were slower and
no better. The opt-in benchmark is
`SearchRetrievalBenchmarkTests.PersonalSnapshotRetrievalQualityBySetup`. Its query sets with
known answers are personal data and live outside this repository.

### Shipping the re-ranker (VIBE-258)

`VibeRails/Models/Reranker/` holds the upstream fp32 `onnx/model.onnx` from Hugging Face revision
`81d1926f`, gzip-compressed, along with its `vocab.txt` (the same git blob as the BertV2 vocabulary)
and an Apache-2.0 `LICENSE.txt` that names the revision and the model's SHA-256. Release archives
carry `Models/Reranker/` beside `Models/BertV2/`, and every installer handles it the way it
handles the embedder. Setup extracts it at build time with SHA-256 `Check:` entries.
`install.ps1`/`install.sh` and `local_deploy.ps1` stage the extraction and replace the installed
file only when its bytes differ. The install scripts skip the re-ranker when a release does not
carry it.

`SearchRerankerSettings` uses `~/.vibe_rails/models/reranker` first. When that has no model, it
falls back to `Models/Reranker/` beside the executable. The VS Code extension never writes to the
install directory, so `prepare-binaries.ps1` stages the extracted model there. The embedder is not
in the VSIX. `download-reranker-model.ps1/.sh` fetch the pinned upstream files as a manual
fallback. `SearchRerankerAssetTests` loads the checked-in asset, and `ReleaseSupplyChainTests`
pins the download hashes and the license to it.
