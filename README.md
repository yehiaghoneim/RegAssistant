# RegAssistant

An Arabic-language RAG assistant over Saudi labour law (نظام العمل السعودي, Royal Decree م/44).

Ask a question in everyday Arabic. It answers from the statute, cites the article and page —
and says plainly when the answer is not in the law instead of inventing one.

.NET 9 · SQL Server · Voyage AI embeddings · Claude Sonnet 5.5

---

## The problem

A worker wants to know whether their employer can make them work on Friday.
The answer is in a 68-page legal document, written in formal Arabic, in an article they
cannot name. They will not read 68 pages, and a general-purpose chatbot will answer
confidently from whatever it half-remembers.

For a legal assistant, a confident wrong answer is worse than no answer. The system has to
be able to say "that is not in this law."

## What it does

1. Extracts the statute's 249 articles from the PDF, each with its page number.
2. Embeds each article and stores the vector in SQL Server.
3. Embeds the question, ranks all 249 articles by cosine similarity, takes the top 5.
4. Sends only those 5 to the model, with a prompt that forbids outside knowledge and
   requires an article + page citation for every statement.
5. Returns structured JSON. `answered: false` means the retrieved text did not contain
   the answer.

Everything runs from one file with a mode switch: `index`, `dump` or `test`.

---

## Results

25-question evaluation set — 15 answerable, 10 that must be refused.
**Every expected article was recorded before the system was run.**

| | |
|---|---|
| Hallucinated answers | **0 / 10** |
| Correct refusals | **10 / 10** |
| Retrieval recall@5 | 12 / 15 as run (see below) |
| Cost per question | $0.019 |
| Cost for the full run | $0.484 |

The refusal set is deliberately graded, not uniform: three questions entirely outside the
subject, four governed by a different statute, and three that sound exactly like labour-law
questions but are absent from this one. The hardest refusal scored **0.468** — higher than
several correct answers — and was still refused.

The full evaluation set and the raw output are in this repository.

---

## What measurement revealed

### 1. No fixed similarity threshold can work here

| | Score |
|---|---|
| Correct answer (overtime pay) | **0.316** |
| Correct refusal (enforcement request) | **0.473** |
| Correct refusal (annual-leave flight ticket) | 0.468 |
| Correct answer (annual leave) | 0.596 |

The ranges do not merely overlap — they invert. Any cutoff that admitted the 0.316 answer
would have admitted three refusals with it. An earlier run put the hardest refusal at 0.482
and the easiest real answer at 0.496, a gap of 0.014.

The system therefore **ranks and takes top-K, and never thresholds**. Thresholds copied from
English-language RAG tutorials do not transfer: Arabic separates more weakly in this
embedding space.

### 2. The answer key is an instrument too — and it was less accurate than the system

Four of the fifteen keys were wrong. In three of those cases the system cited a **more
precise article than the key specified**:

| Question | Key said | System cited | Which was right |
|---|---|---|---|
| Injury, employer claims negligence | art. 137 (financial aid) | **art. 139** (the three exemptions — negligence not among them) | the system |
| Transfer to a distant site | art. 60 (different duties) | **art. 58** (transfer requiring a change of residence) | the system |
| Let go after six weeks | art. 53 (probation must be in writing) | **art. 54** (no compensation during probation) | the system |

The cause was identical in all four: the keys were written from 120-character truncated
retrieval snippets, while the system read the full articles. Reading an excerpt and
believing you know the article is precisely the failure the project exists to catch.

This is why the test set is written before the system runs, and why the keys are taken from
the statute rather than from retrieval output — a key built from what the system returned
makes recall 100% by construction.

### 3. Colloquial phrasing is the real retrieval limit

> "اتقبلت في شغل جديد وبعد شهر ونص قالولي مش هنقدر نكمل مع بعض"
> *(I started a new job and six weeks in they told me it wasn't working out)*

The governing article did not appear in the top 5 at all. There is no lexical overlap
between how a person describes being let go and how the statute describes termination during
a probationary period. This is the clearest case in the set of retrieval, not the model,
being the bottleneck — and the reason retrieval is scored separately, before the model sees
anything.

### 4. Cost is an output problem, and does not grow with the corpus

| | Per question | Share of spend |
|---|---|---|
| Input | 1,980 tokens | 31% |
| Output | 894 tokens | **69%** |

Input is fixed by design — always the system prompt plus five articles — so adding a second
statute does not change the price per question. Only answer length does. The model also
tends to volunteer adjacent entitlements beyond what was asked, which is the first
prompt change worth measuring.

---

## Design decisions

**`VARBINARY(MAX)` and cosine in C#, not a vector database.** The corpus is 249 rows; a
brute-force scan is microseconds. A vector store would add an operational dependency for no
measurable gain at this size. The interface is narrow enough to add a second implementation
later as a comparison.

**Chunk at article boundaries, not fixed windows.** An article is the unit a legal citation
refers to. Fixed windows split articles and produce citations that point at nothing.

**Corpus versioning rather than delete-and-rewrite.** Labour law is amended; `CorpusVersion`
and `IsActive` keep superseded text queryable. `CorpusName` scopes every read, so adding
another statute is a data change rather than a rewrite.

**Saudi labour law rather than internal employer regulations.** A published statute means the
documents, the evaluation set and the raw results can all live in this repository. Nothing
here depends on data that cannot be shown.

**Text-extractable PDFs only.** Scanned pages are reported explicitly rather than silently
skipped. OCR is out of scope.

---

## Extraction notes

The statute's articles are headed `المادة <ordinal>:`. Four things the extractor had to survive:

- **Multi-word ordinals.** `المادة الحادية عشرة بعد المائة:` — an earlier pattern allowed one
  word after `المادة` and found 20 articles instead of 245.
- **Footnotes** formatted like headings (`المادة بناء1 على المرسوم الملكى:`). Filtered *before*
  slicing, because a false heading between two real ones truncates the preceding article.
- **Cross-references.** `المادة الرابعة بعد المائة من هذا النظام في الحالات الآتية:` is a
  reference inside another article. It created a phantom article and truncated the real one.
  A genuine heading never contains `من هذا النظام`. Fixing this took the count from 250 to
  **249 = 245 numbered + 4 مكرر** — a number that finally accounts for itself.
- **Repealed articles,** whose body is just `)ملغاة(` — about 11 characters. An early
  `body.Length > 20` guard silently dropped articles 236–241.

Arabic in this PDF arrives as Unicode **presentation forms** (`ﻋﺪﻟﺖ` rather than `عدلت`).
Every regex fails until the text is `NFKC`-normalised. Matching a model-returned citation
against an expected one needs further normalisation: tāʾ marbūṭa against hāʾ, the hamza
forms, alif maqṣūra, and whitespace removed entirely.

An incidental finding: repealed articles act as a sink for out-of-scope queries. Their
near-empty bodies produce vectors roughly equidistant from everything, so they surface as the
top candidates for questions about gold prices and football scores. Harmless, but it explains
the shape of those results.

---

## Limitations

- Scanned PDFs are not handled; OCR is out of scope.
- One statute. A second corpus is the next measurable experiment — the same 25 questions run
  before and after.
- No re-ranking, no multi-turn conversation, no UI.
- The index is not refreshed automatically when the law is amended.
- 25 questions is a small sample. Individual rates move several points on one item.

## Running it

Set `ANTHROPIC_API_KEY` and `VOYAGE_API_KEY` as environment variables, point `PdfPath` at the
statute, create the database, then set the mode at the top of `Program.cs`:

```
index  →  extract, store and embed (~11 minutes on the Voyage free tier)
dump   →  top-10 candidates per question, for building the answer key
test   →  full evaluation → summary.txt, detail.txt, results.tsv
```

Test mode validates every expected article against the index before calling the model, and
stops if any is missing — a broken answer key should not cost 25 model calls.

## Next

Tighten the prompt against over-answering and measure the effect on both correctness and
cost. Then add نظام الإقامة as a second corpus and re-run the same questions.