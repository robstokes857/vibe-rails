# Outbound image compression

## Initial release (VIBE-421)

The public `image_compression` switch, the effective provider TokenSaver setting and
a nonempty compression plan must all be active. Pause disables the image pass. The
independent [upload limit](README.md#following-one-request-through-the-system)
applies to the original request. The text ceiling is always 10 MiB of original input.

[OutboundImages](OutboundImages.cs) examines up to 24 MiB of unsigned, unencoded JSON
on the provider POST paths. It accepts typed inline PNG and JPEG values in user content
and tool results for Responses, Messages and Chat Completions. It never follows a URL,
opens an attachment or calls a model. Only the selected string tokens are replaced.
Malformed or duplicate fields and unsupported sources keep their originals.

The first pass needs a screenshot or overview cue. Precision tasks, computer-use tools,
code, logs and layout comparisons veto new resizes. Text cues use whole words, so
“login” does not match “log”. Each image uses the conversation through its own message.
Repeated images reuse their first decision within the request and, when the terminal
session ID is available, across turns. The process keeps up to 16,384 decisions keyed
by session ID and image hash, separate from the codec cache. Later messages cannot
change the eligibility of an image in an unchanged conversation prefix.
[ScreenshotCodec](ScreenshotCodec.cs)
also checks for dense contrast and closely spaced edges along both axes. This is a
conservative heuristic. It cannot prove semantic legibility or recognize every control
workflow. Computer-control clients should retain their original coordinate space.

The codec accepts opaque noninterlaced 8-bit RGB/RGBA PNG and baseline single-scan
three-component JPEG with limited metadata. Animation, unrecognized chunks, orientation
metadata and transparency cause passthrough. It tries 95% of each dimension with
pixel-centered bilinear interpolation, preserving aspect ratio to whole-pixel rounding.
It never crops or enlarges. The result needs more than 128 bytes of file savings, shorter
base64 and a smaller complete JSON token. Output carries a format-native software marker
so resubmitting a forwarded copy cannot compound the resize.

Bounds include 100,000 JSON tokens, eight image positions, 8 MiB per encoded token,
640 × 480 minimum, 4,096 per axis, 8.5 million pixels per raster and 12 million per
request. A single codec runs per process. A 16 MiB in-memory SHA-256 keyed cache
includes declined conversions. No image cache is written to disk.

## Review measurements

Automatic Board research uses `OutboundImages.OptimizeOpenAiAsync` before upload. It takes
the effective Codex saver settings and the shared image flag. It shares the text cues,
precision exclusions, pixel budget, codec, cache and smaller-output checks. Research prepares
one batch per attempt and reuses it across provider steps. The desktop records content-free
image metrics in the research log. The original attachments stay unchanged.

The existing local exchange database records `ImagesResized`, `ImageCacheHits`,
`ImageBytesSaved`, `ImageMicroseconds` and `ImageSkips` (reason counts). For the first
week, group by provider and status and compare cold and warm processing costs.
Treat non-2xx rows as attempted work only. No extra prompts or images are collected.
Live activity includes total wire bytes saved and the image portion. Text reporting
uses the post-image baseline. Export and Replay subtract the ASCII token delta before
estimating text tokens, including on provider failures. Older rows have no adjustment.
No vision-token estimate is made.

JPEG support uses [LibJpeg.NET](LibJpeg.NET-license.txt), based in part on the work
of the Independent JPEG Group.

## Historical design (VIBE-419)

The original research below is retained for context. Its proposed eligibility, memory,
lossless encoding and text-order rules have been superseded by the release above.

**Proposed component contract · VIBE-419 · No runtime change in this spike**

When TokenSaver is active, try a lossless, same-format rewrite of each supported
inline image on the outgoing request. Send the smaller encoding only if it preserves
the image and shortens the serialized request. A valid result can save zero bytes.

This applies equally to photos, scans, diagrams, code, user attachments and computer
screenshots. A photograph can contain a terminal, and a generic tool can return a
click target. Treat every image as coordinate-sensitive. Never infer safety from the
tool name or from a guess about what the picture shows.

## What the agent receives

| Input | Decision |
| --- | --- |
| Fewer than **4,096 pixels** | Skip tiny icons. Check area so a long strip of text can qualify even if one side is short. Validate both dimensions and multiply in checked 64-bit arithmetic. A 64 × 64 image qualifies. |
| Static RGB or RGBA PNG, 8 bits per channel, non-interlaced | Recompress the existing filtered scanlines. Keep every sample, including RGB under transparent pixels, and all supported non-image chunks. |
| Baseline, single-scan, 8-bit grayscale or three-component photographic JPEG | Optimize Huffman tables over the original quantized coefficients. Keep sampling, quantization and metadata. The same rule protects a JPEG screenshot. |
| Higher resolution within the resource limits below | Use the same algorithms at full resolution. Never resize, crop, rotate, resample, flatten alpha, change format or lower `detail`. |
| Other input | Pass through, including animated or multi-picture files, GIF, WebP, unsupported PNG/JPEG variants, signed assets, malformed data and mismatched media types. |

The only small-image exemption is the pixel count. File size alone says little
about visual complexity. Resource limits protect the relay even for a very small
compressed file that declares a huge raster. Never read a file path, dereference a
URL, modify the caller's buffer or update an attachment. The optimizer works in
memory. It creates no temporary files, persistent cache or additional content logs.
The relay's existing local exchange log still contains the original and forwarded
requests, which can both contain images.

Measure savings in UTF-8 JSON bytes before HTTP content encoding.
[OpenAI vision](https://developers.openai.com/api/docs/guides/images-vision) depends
on model, detail and image sizing. [Claude vision](https://platform.claude.com/docs/en/build-with-claude/vision)
describes visual tokens in terms of patches. Preserving dimensions and detail gives
no basis for claiming lower vision token usage. Existing provider resizing, rejection
limits and the caller's screen-to-display mapping still apply. The proxy must add
no coordinate conversion of its own.

## Where to apply it

1. Keep the effective per-provider switch and pause in
   [LlmProxySettingsService.Resolve](../VibeRails/Services/LlmProxy/LlmProxySettingsService.cs).
   Retain inherited settings for older installs. An explicit empty stage override
   still means run nothing. In each route, gate the image pass on the effective
   saver switch and `!plan.IsNoOp`. Keep the provider's tool allowlist check on
   the text pass only. Existing active selections get image compression without
   adding an ID to a saved list. No new setting, opt-in, staged rollout or token
   benchmark.
2. Share the image pass across [Responses](Minify/CodexBodyTransform.cs),
   [Messages](Minify/AnthropicBodyTransform.cs) and
   [Chat Completions](Minify/ZaiBodyTransform.cs). This covers both OpenCode routes
   and [Grok's two dispatch paths](Minify/CliChatBodyTransform.cs) too. Keep the
   current authenticated POST and path gates. Accept plain UTF-8 JSON only. Leave
   encoded, signed or digest-bound bodies intact.
3. Run once **before** the text rewriters. Their early returns require eligible
   tool text and would miss image-only turns. Use a separate structural walk with
   `Utf8JsonReader`. Match the following paths regardless of property order.
   Text tool allowlists and text captures continue to apply only to text.

| Envelope | Eligible image field |
| --- | --- |
| Responses `input[]` user message, with or without `type: "message"` | `content[]` part of type `input_image` → `image_url` |
| Responses `function_call_output` or `custom_tool_call_output` | `output[]` part of type `input_image` → `image_url`, including code-mode and MCP results |
| Responses [computer use](https://developers.openai.com/api/docs/guides/tools-computer-use) | `computer_call_output.output` of type `computer_screenshot` → `image_url` |
| Claude user message | `messages[].content[]` image or [tool_result](https://platform.claude.com/docs/en/agents-and-tools/tool-use/computer-use-tool) → `content[]` image, with `source.type == "base64"`, `source.media_type` and `source.data` |
| Chat Completions | User or supported tool `messages[].content[]` part of type `image_url` → `image_url.url` |

Only accept a complete inline `data:image/png;base64,…` or
`data:image/jpeg;base64,…`, or the equivalent Claude source. Verify canonical
base64, signature and container. Skip remote references, file IDs, text that happens
to contain base64, tool arguments, assistant output, metadata and unknown shapes.
Never search the raw body for a matching substring.

Record byte ranges only after confirming their enclosing objects. Reject ambiguous
duplicates, invalid JSON, trailing data or overlapping ranges before committing any
edits. Preserve every byte outside selected string tokens, including whitespace,
number spelling, cache directives, call IDs and image order. Compare the **complete
replacement token** with its original UTF-8 span including escapes and data URL
prefix. Require a shorter canonical base64 payload, a shorter serialized token
and a smaller total body. Never count escape normalization alone as a win.
On a tie, growth, local codec error or verification failure retain that original
token. Keep sound siblings. On a structural or assembly failure use the original
body. Recompute Content-Length through the relay. Propagate cancellation and client
I/O errors without attempting to replay an incomplete request.

## Lossless encoders

- **PNG** — Follow the [PNG specification](https://www.w3.org/TR/png-3/).
  Validate signature, lengths, order, CRCs, a single IHDR, consecutive IDATs
  and terminal IEND. Allow only reviewed ancillary chunks, including color,
  physical dimensions and orientation. Reject animation, unknown unsafe chunks
  and embedded signatures. Copy ancillary bytes without expanding profiles or
  text. Stream the concatenated IDAT zlib stream through
  [ZLibStream](https://learn.microsoft.com/en-us/dotnet/api/system.io.compression.zlibcompressionoptions)
  at fixed level 6, default strategy, 64 KiB blocks, no intermediate flushes.
  Require a complete single stream with valid checksum, no trailing bytes,
  legal row filters and exactly `height × (1 + width × channels)` inflated bytes.
  Emit one new IDAT with fresh length and CRC. Verify the candidate against a
  digest of the same filtered bytes. A short read or end of input alone does
  not prove a valid zlib trailer. Test truncated streams explicitly.
- **JPEG** — Use the lossless transform in a pinned, packaged
  [libjpeg-turbo](https://github.com/libjpeg-turbo/libjpeg-turbo/blob/3.2.1/src/turbojpeg.h)
  build. Use `tj3Transform` with `TJXOP_NONE`, `TJXOPT_OPTIMIZE`, all markers
  copied, strict warnings and fixed output capacity. Set memory, pixel and scan
  limits before reading the header. Never round-trip through RGB or assign a
  quality score. Check dimensions, component layout, quantization and
  ordered APP/COM payloads including EXIF orientation and ICC against the source.
  Decline progressive, arithmetic, CMYK, MPO, gain maps, unknown interpretations
  and trailing data. Use a small Native AOT-compatible `[DllImport]` binding,
  load only from a trusted install path, ship [license notices](https://github.com/libjpeg-turbo/libjpeg-turbo/blob/3.2.1/LICENSE.md)
  and test each Native AOT target. A missing or incompatible codec keeps the
  JPEG unchanged. No shell, executable lookup or general image editor.

## Bounded work and resend behavior

These are proposed hard limits for the first implementation. Test them with
adversarial headers, pooled buffers larger than requested and concurrent requests.

| Limit | Behavior |
| --- | --- |
| 24 MiB input for the image pass | Buffer qualifying requests up to this size. Keep the existing 10 MiB **text** ceiling, applied to the image pass result. An 11 MiB image request can shrink to 9 MiB and then qualify for text cleanup. |
| 64 eligible positions and 100,663,296 pixels per request | Visit in wire order. Count pixels before cache lookup, including repeats. This allows 12 full 4K frames. Stop at the first exhausted budget and leave remaining image tokens unchanged. Bound JSON depth to 64 and PNG chunks or JPEG markers to 4,096 per image. |
| 16 MiB file after base64 decoding, 16,384 pixels per axis | Check base64 length before allocation. Cap PNG at 33,554,432 pixels and JPEG at 16,777,216. Cap JPEG coefficient workspace at 64 MiB with a checked preflight based on actual padded blocks and sampling. Decline over-budget inputs before decoding. |
| One encoder at a time per proxy process | Serialize encoding with a cancellation-aware wait and bounded scratch space. Abort candidate output once it cannot shrink the original token. Stream PNG rows and cap every intermediate buffer. No deadline-based choice of quality. |
| 16 MiB, 128 entries per terminal session | Cache successful compressed bytes or a no-benefit marker in memory. Key by SHA-256 of original file bytes, format and codec policy version. Recheck serialized size at each occurrence. Skip transient failures, clear on session end and keep image data and hashes out of diagnostics. |

Pin the encoder build and settings per release. An uncached resend, an eviction
and a cache hit must give the same answer. Require `f(f(image)) == f(image)`.
Test with appended history and a fresh process. Crossing the hard body ceiling
returns the original request and can change a previously optimized prefix.

### The relay shares the memory budget

The three transforms decline a declared body over 10 MiB. Since VIBE-420,
[CaptureRequestAsync](LlmProxyRelay.cs) can buffer up to 100 MiB for a declared
request and share the unchanged original and forwarded copies. Unknown-length
overflow during a rewrite still uses a
[PrefixedBodyStream](Minify/PrefixedBodyStream.cs). The proposed 32 MiB capture
budget below would now affect requests accepted and scanned today. Coordinate it
with VIBE-421 to preserve inspection coverage above that threshold.

- Consolidate request reading and capture under one counted reader, including
  off, paused and declined routes. Cap full exchange capture at 32 MiB per request
  without raising the server's acceptance limit. Forward requests over 24 MiB
  unchanged, including those still within the capture limit. Preserve full before
  and after capture where supported, including the existing decoy inspection.
  Keep the current omitted-body behavior for unknown-length requests that
  previously overflowed at 10 MiB. Rewriting them must not expand retention.
  Never store the intermediate image-pass body in place of either capture.
- For declared lengths above the capture bound, stream without a full read.
  For chunked or HTTP/2 bodies, read at most the remaining allowance plus one,
  then forward the buffered prefix exactly once followed by the unread stream.
  Keep the lease until the send finishes. Record the exchange and explicitly
  identify unavailable bodies. Never parse a partial prefix as complete JSON or
  report skipped inspection as a clean result. Exercise the host's actual accepted
  size range so no currently inspected request loses decoy coverage.
- Budget the whole operation. Two 24 MiB byte buffers and two UTF-16 captures
  alone can consume 144 MiB. Share unchanged storage, avoid `ToArray` copies,
  release intermediate leases promptly and reserve capacity before reading.
  Include codec scratch, pool bucket sizes, response capture, pending exchanges
  and the decoy queue in peak-memory tests. Bound concurrent reservations by
  bytes per process and release them on every exit, including disconnects. Keep
  the CPU work permit separate so a long SSE response never holds the encoder.

## Accounting

Let **B** be the original JSON byte count, **I** the count after images and
**F** the final count after ordinary text processing. For a delivered 2xx request
report `B − I` image bytes and `I − F` text bytes separately. Total transfer
reduction is `B − F`. For example, shrinking 12,000 image bytes and 80 text
bytes yields 12,080 fewer bytes and a text estimate of 20 tokens.

- Carry the split through [the transform result](Minify/ToolOutputRewriteResult.cs)
  and [the event contract](ILlmProxyEventSink.cs). Keep tool counts text-only.
  Pass **I and F** to [the existing tally](../VibeRails/Services/LlmProxy/LlmProxyEventSinkAdapter.cs)
  when text was evaluated. An image-only rewrite contributes zero text savings.
  This protects [session, month and lifetime estimates](../VibeRails.Data.Abstractions/DB/ITokenSavingsStore.cs)
  and [published increments](../VibeRails.Data.Sqlite/DB/TokenSavingsPublishStore.cs)
  without repricing history. Use actual total bytes for the transfer indicator.
- [Replay](../VibeRails.Data.Sqlite/Replay/ReplayStore.cs) independently divides
  the exchange **character** delta by four. Keep actual before/after bodies and
  lengths. Add a nullable image character delta alongside the exchange in
  [LlmExchangeLogStore](../VibeRails.Data.Sqlite/DB/LlmExchangeLogStore.cs),
  measured over the replaced UTF-16 spans. Subtract it before replay estimation,
  even for rejected exchanges. An omitted body contributes zero to both the
  stored character delta and its image adjustment. Use the existing calculation for old
  rows or an older schema. Use automatic additive setup, schema tests and no
  backfill. Older replay binaries cannot interpret the new field. Keep the live
  and published text tally safe for those versions as well.

## Implementation and verification order

Deliver these changes together with the existing saver defaults. The sequence
below is for building and testing the feature.

1. **Lock down the relay and meters.** Add tests for declared, chunked and
   HTTP/2 bodies one byte below, at and above 10, 24 and 32 MiB. Verify exact
   upstream bytes, Content-Length where known, capture, decoy inspection, aborts
   and released buffers. Test image-only, text-only, mixed, zero-win and non-2xx
   cases through replay, persistence and publication, including mixed-version rows.
2. **Build the codecs.** Use a 16 × 16 icon and 63 × 65, 64 × 64 and 17 × 241
   fixtures (4,095 / 4,096 / 4,097 pixels). Assert skip / attempt / attempt.
   Include a normal photo, already optimized JPEG, rotated EXIF photo with ICC,
   4K image, 10 px code glyphs, transparent colors and 1 px lines. Independently
   decode before and after. Require equal dimensions, orientation, color metadata,
   every pixel and original file and attachment hashes. Test ties, larger output,
   corruption, bad CRC, truncation, invalid base64, animation and expansion limits.
3. **Wire the typed paths.** Add [transform tests](../Tests/TokenSaver)
   and [proxy integration tests](../Tests/Routes) with user and tool images,
   multiple formats, repeated images, shuffled keys, escaped strings, lookalikes,
   malformed JSON, valid siblings of bad images and image-only turns. Check exact
   unrelated bytes and unchanged text behavior. Exercise fresh and legacy settings,
   empty overrides, per-provider off, pause and resume. Off and pause must make
   zero codec and cache calls.
4. **Verify control and delivery.** On a 1920 × 1080 synthetic desktop, hit-test
   known targets at (4, 4), (760, 443) and (1898, 1061) before and after the actual
   provider transform. Include both generic tool output and native computer-use
   forms. Compare every pixel and the target boundaries. Run warm/cold resend,
   cache eviction, concurrent memory and Native AOT packaging tests on supported
   platforms. No live clicks, user images or provider billing experiment are needed.
