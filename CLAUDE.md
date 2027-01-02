# RegAssistant — working notes

Arabic-language RAG over Saudi labour law (نظام العمل السعودي, Royal Decree م/44, 1446H).
Answers questions in Arabic, cites the article and page, and **refuses when the answer is not in the retrieved text**.

Single C# console project, .NET 9, top-level statements.

---

## Read this before changing anything

Every number and gotcha below was measured or hit in practice on this project.
Don't replace a measured value with a tutorial default.

---

## Stack

| | |
|---|---|
| Runtime | .NET 9 (win-x64) |
| PDF text | `UglyToad.PdfPig` |
| Store | SQL Server, `VARBINARY(MAX)` vectors, cosine in C# |
| Embeddings | Voyage AI `voyage-4`, 1024 dims |
| Answering | Anthropic `claude-sonnet-5-5` |

### Pinned versions — do not "upgrade"

**`Microsoft.Data.SqlClient` must stay at `6.0.2`.**
Version 8.0.0 has no `net9.0` asset. NuGet silently falls back to the `netstandard2.0`
reference stub, which compiles fine and then throws at runtime:

```
Microsoft.Data.SqlClient is not supported on this platform.
```

Newest ≠ correct. NuGet does not warn; it falls back and fails at runtime.

---

## Run modes

One const at the top of `Program.cs` selects the mode. There is no commented-out code —
do not reintroduce any.

```csharp
const string Run = "test";   // "index" | "dump" | "test"
```

| Mode | What it does |
|---|---|
| `index` | Extract from PDF → SQL → embed. ~11 min (Voyage free tier). |
| `dump`  | Top-10 candidates per question → `candidates.txt`. For building the answer key. |
| `test`  | Full evaluation → `summary.txt`, `detail.txt`, `results.tsv`. ~2 min. |

---

## Code layout (top-level statements)

```
using directives   →  top
statements         →  middle
local functions    →  bottom
```

Adding a function anywhere but the bottom breaks the build with confusing
"name does not exist in the current context" errors. This cost three debugging
cycles. When adding a helper, **append it at the end of the file.**

---

## Schema

```sql
CREATE TABLE RegulationChunks (
    Id            INT IDENTITY PRIMARY KEY,
    CorpusName    NVARCHAR(200)  NOT NULL,   -- expansion point: one row-set per law
    DocumentName  NVARCHAR(400)  NOT NULL,
    PageNumber    INT            NOT NULL,
    ArticleRef    NVARCHAR(200)  NULL,       -- e.g. "المادة التاسعة بعد المائة:"
    ChunkText     NVARCHAR(MAX)  NOT NULL,   -- stored as "{ref} {body}" on purpose
    Embedding     VARBINARY(MAX) NULL,       -- DATALENGTH = 4096 (1024 floats)
    CorpusVersion NVARCHAR(100)  NOT NULL DEFAULT N'م/44 - 1446هـ',
    IsActive      BIT            NOT NULL DEFAULT 1,
    IndexedAt     DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME()
);
```

`ChunkText` includes the article reference deliberately — the reference is part of what
gets embedded, which helps retrieval on questions that name an article.

All reads and the index-mode `DELETE` are scoped `WHERE CorpusName = @corpus`.
Never `DELETE FROM RegulationChunks` unscoped.

---

## Decisions (ADRs)

1. **`VARBINARY(MAX)` + cosine in C#, not a vector database.**
   The corpus is ~250 rows. A brute-force cosine over 250 vectors is microseconds.
   Qdrant / pgvector / Mongo Atlas would add an operational dependency for no measurable
   gain at this size. The interface is narrow enough that a second `IVectorStore`
   implementation can be added later as a *comparison*, not a replacement.

2. **Rank and take top-K. Never threshold on cosine score.**
   See "Measured scores" below. The gap between the hardest correct refusal and the
   easiest real answer was **0.014** in one measurement run. No fixed cutoff survives that.

3. **Chunk at article boundaries, not fixed-size windows.**
   A legal article is the unit a citation refers to. Fixed windows split articles and
   produce citations that point at nothing.

4. **Text-extractable PDFs only.** Scanned pages are reported explicitly, not silently
   skipped and not OCR'd. OCR is out of scope for v1.

5. **Batch Voyage requests.** Free tier is 3 RPM — one request per text hits 429 immediately.

6. **Corpus versioning, not delete-and-rewrite.**
   Labour law is amended. `CorpusVersion` + `IsActive` keep the superseded text queryable
   instead of destroying it.

7. **User-chosen corpus scope with an announced fallback.**
   When a second corpus exists, the user picks the law; if `answered = false`, the system
   says so rather than silently searching elsewhere.

---

## Measured numbers

### Cosine score bands (Arabic, voyage-4, small sample — do not treat as thresholds)

| Question type | Observed range |
|---|---|
| Entirely out of scope | 0.204 – 0.303 |
| Another law (e.g. social insurance) | 0.287 – 0.368 |
| Plausible but absent (e.g. remote work) | 0.374 – 0.482 |
| Present in the corpus | 0.489 – 0.604 |

**The bands overlap across runs.** One measurement had the hardest refusal at 0.482 and the
easiest real answer at 0.496. Arabic separates more weakly in embedding space than English —
thresholds copied from English tutorials do not transfer.

### Retrieval baseline (8-question sample, pre-fix index)

Correct article ranked **#1 in 3 of 4** answerable questions; **#2** in the fourth.
Record any change against this.

### Cost and limits

| | |
|---|---|
| Voyage free tier (no payment method) | **3 RPM, 10K TPM** |
| `voyage-4` paid | $0.06 / M tokens; 200M free tokens |
| `voyage-3` | **older model, no free tokens** — do not use |
| Sonnet 5.5 per question | ~1,790 in / ~595 out ≈ **$0.01** |
| Full 30-question run | ~$0.30 |

Indexing uses `BatchSize = 8` and `Task.Delay(21_000)`.
Query embedding for the whole test set goes in **one** call (30 questions ≈ 600 tokens),
so the test loop has no Voyage delay at all.

---

## Arabic text handling

### Presentation forms

Arabic in this PDF arrives as Unicode **Presentation Forms** — `ﻋﺪﻟﺖ` instead of `عدلت`.
Every regex and comparison fails until normalised:

```csharp
text.Normalize(NormalizationForm.FormKC)   // NFKC
```

`Clean()` also strips diacritics (`\u064B-\u0652`) and tatweel (`\u0640`).

### Article reference matching

Comparing a model-returned citation against an expected reference needs normalisation,
not string equality. `NormRef()` handles:

- تاء مربوطة ↔ هاء (`الثانية` / `الثانيه`)
- الهمزات → ألف (`أ إ آ` → `ا`)
- ألف مقصورة → ياء (`ى` → `ي`)
- **all whitespace removed** (`و التسعون` / `والتسعون`)

Still not handled: `عشر` vs `عشرة` mid-string. The guard (below) catches those.

### Console output

Windows console cannot render Arabic bidi/shaping. The data is fine; the display is not.
**Write results to UTF-8 files**, don't read them off the console.

---

## Extraction notes

Article headings are matched with:

```csharp
Regex.Matches(text, @"المادة\s+[^:]{2,60}:")
```

Four things this had to survive:

1. **Multi-word ordinals.** `المادة الحادية عشرة بعد المائة:` — an earlier pattern allowed
   only one word after `المادة` and found 20 articles instead of ~245.

2. **Footnotes.** `المادة بناء1 على المرسوم الملكى:` looks like a heading.
   Filtered by `isFootnote` — and the filter is applied **before slicing**, because a
   false heading sitting between two real ones truncates the preceding article's body.

3. **Cross-references.** `المادة الرابعة بعد المائة من هذا النظام في الحالات الآتية:`
   is a reference *inside* المادة السادسة بعد المائة, not a heading. It created a phantom
   article and truncated the real one. A real heading never contains `من هذا النظام`,
   so that phrase is in the `isFootnote` filter.

4. **Repealed articles.** Body is just `)ملغاة(` — about 11 characters. An early
   `if (body.Length > 20)` silently dropped articles 236–241. The leading footnote number
   is stripped first and the threshold is now `> 3`.

**Expected count: 249** = 245 numbered + 4 `مكرر`.
A count of 250 means the cross-reference filter is missing.

---

## Evaluation methodology

The test set is `(string Q, string[]? Expected)[]`:

- `Expected = null` → the system **must refuse**
- `Expected = refs` → must answer and cite at least one of them

Target: 20 answerable, 10 refusals.

### Rules that are not optional

**Write `Expected` before running, from the PDF.**
Filling it in from what the system returned makes `recall` 100% by construction.
`candidates.txt` tells you *where to look*; the PDF decides.
In the first review, **3 of 5 hand-written keys were wrong** — they named articles that
sounded right but said something else. A bad key makes a working system look broken.

**Don't phrase questions in the law's own words.**
`"فترة الإشعار"` is the statute's term. Use what an employee would actually type.
Otherwise retrieval is artificially easy.

**Verify that refusal questions are genuinely absent.** `Ctrl+F` the PDF.

### Guard

Test mode validates every `Expected` against the index before calling the model,
and writes `bad-refs.txt` and stops if any reference is missing or still a placeholder.
This exists so a broken answer key doesn't burn 30 model calls.

### Verdicts

| Verdict | Meaning |
|---|---|
| `AnsweredCorrect` | answered, cited an expected article |
| `AnsweredWrongRef` | answered, cited something else — **the dangerous one** |
| `MissedAnswer` | refused when it should have answered |
| `RefusedCorrect` | refused as expected |
| `HALLUCINATED` | answered when nothing supported it — **must be 0** |
| `ParseError` | response was not valid JSON |

Retrieval is scored **before** the model sees anything (`hit`), so a failure can be
attributed to retrieval or to the prompt, not guessed at.

### Changing the prompt

The system prompt and the retrieval settings are **under test**. Do not adjust them to
make a run look better. Establish the baseline first, change one thing, re-run, compare.

---

## Out of scope for v1 (deliberate)

Scanned PDFs / OCR · web or Angular UI · multi-turn conversation · re-ranking ·
automatic re-index on amendment · fine-tuning (teaches format, not facts — knowledge
comes from retrieval).

---

## Anthropic .NET SDK shapes

These were all wrong on first guess. Read the SDK source rather than guessing.

```csharp
var client = new AnthropicClient();              // reads ANTHROPIC_API_KEY from env

var response = await client.Messages.Create(new()
{
    Model     = Anthropic.Models.Messages.Model.ClaudeSonnet5_5,
    MaxTokens = 2048,
    System    = SystemPrompt,
    Messages  = [new UserMessageParam { Content = text }]   // not new MessageParam(...)
});

foreach (var block in response.Content)
    if (block.TryPickText(out var tb))            // not IsText() / AsText()
        sb.Append(tb.Text);
```

- Images: `new Base64ImageSource { Data = b64, MediaType = MediaType.ImagePng }` (object initializer).
- `temperature` / `top_p` / `top_k` were **removed** on Opus 4.7+. Omit them or get a 400.
- Voyage returns embeddings in **unspecified order** — always `OrderBy(d => d.index)`.

---

## Secrets

`ANTHROPIC_API_KEY` and `VOYAGE_API_KEY` come from environment variables.
Never hard-code a key, never paste one into a chat or an issue. If one is exposed, revoke
and rotate it — don't reuse the same key in a new place.

`test-docs/` is gitignored and must stay that way.
