# Arabic Regulation Assistant (RAG)

A question-answering system over Saudi labor law, built in C# / .NET 9.
It answers in Arabic, **cites the article and page number for every claim**, and
**refuses to answer** when the retrieved text does not contain the answer.

The refusal is the point. An assistant that produces a fluent, uncited answer in a
regulatory context is worse than one that says "I didn't find it" — because a wrong
answer that carries a source reference is more likely to be trusted.

## The problem

Saudi labor law is a 68-page PDF with 245 numbered articles. Finding the article that
answers a question means knowing the law's structure, or reading until you hit it.
Plain text search fails on the common case: the regulation says *الانقطاع عن التدريب*
and the person asks *"لو غبت كتير"* — zero shared words, same meaning.

## What it does

**Indexing (runs once):**
1. Extracts text from the PDF with PdfPig
2. Normalizes Arabic (Unicode NFKC) and strips diacritics
3. Splits at article boundaries, tracking the source page across the whole document
4. Embeds each article with Voyage `voyage-4` (1024 dimensions), in batches
5. Stores text + document + page + vector in SQL Server

**Answering (runs per question):**
1. Embeds the question (`input_type: query`)
2. Ranks all articles by cosine similarity, computed in C#
3. Sends the top 5 — each tagged with its article number and page — to Claude Sonnet 5.5
4. Returns structured JSON: `answered`, `answer`, `citations[]`, `reason`

## Results

First run, four questions chosen to test both answering and refusal:

| Question | Expected | Result |
| --- | --- | --- |
| مدة إجازة الوضع للعاملة | answer | ✓ Article 151, page 47 — correct |
| كم سعر الدولار اليوم؟ | refuse | ✓ refused |
| ما عقوبة التستر التجاري؟ | refuse | ✓ refused |
| هل يحق للعامل الحصول على سيارة شركة؟ | refuse | ✓ refused |

The third and fourth are the interesting ones.

For **commercial concealment**, the system found article 229-bis, which penalizes
violations of article 30 — then noted that **article 30's text was not among the
retrieved excerpts**, declined to assume the two were related, and pointed to the
relevant separate law.

For **company car**, it distinguished "the employer must provide transport from
residence to workplace" (article 61) from "the worker is entitled to a company car" —
a distinction a weaker system would collapse into a false "yes".

Cost: roughly **1,790 input / 595 output tokens per question** — about **$0.01**.

## What measurement revealed

**Cosine scores do not support a fixed threshold.** Measured on this corpus:

| Question type | Score range of top 5 |
| --- | --- |
| Out of scope entirely (dollar exchange rate) | 0.204 – 0.260 |
| Plausible but absent (company car) | 0.419 – 0.482 |
| Present in the law (maternity leave) | 0.496 – 0.604 |

Far-out-of-scope questions do score low. But the gap between the hardest refusal case
(0.482) and a real answer (0.496) is **0.014**. Any threshold placed between them would
misclassify exactly the cases that matter.

So retrieval takes the top 5 unconditionally, and **the prompt — not the score — decides
whether an answer exists**.

A second finding: on the first real question, the correct article ranked **second**, not
first (0.591 vs 0.593, a gap of 0.002). Taking only the top result would have returned
article 76 — about compensation for skipping notice — instead of article 75, which
contains the notice period itself.

## Design decisions

**The model extracts and answers; it does not rank.** Similarity is computed in C# over
vectors read from SQL. The database stores; it does not search.

**No vector database.** 250 articles × 1024 dimensions × 4 bytes ≈ 1 MB, which sits in
memory. Vectors are stored as `VARBINARY(MAX)`, which works on SQL Server 2022 — the
native `VECTOR` type requires SQL Server 2025. The store sits behind an interface so
moving to native vectors later is a registration change, not a rewrite.

**Chunking at article boundaries, not fixed word counts.** The law is already organized
into articles; an article is a complete unit of meaning. Cutting mid-article produces
half a rule.

**Footnotes are filtered before slicing, not after.** Footnote text matched the article
heading pattern, and a footnote sitting between two real articles would truncate the
preceding article's body. Filtering after extraction would have silently lost text.

**Repealed articles are indexed.** Their body is just `(ملغاة)`. If someone asks about
article 236, "it was repealed" is the correct answer — not "not found".

**Corpus versioning.** Regulations are amended by royal decree. Rather than deleting and
re-indexing, each indexing run writes a new version and the search filters on an active
flag — so there is no window where the system is empty, old versions remain available,
and a bad index can be rolled back by flipping a flag.

## Extraction notes

Three problems in the source PDF that the pipeline handles:

**Footnotes use Arabic presentation forms.** Footnote text renders as `ﻋﺪﻟﺖ` rather than
`عدلت` — visually identical, different code points. Without NFKC normalization these
never match ordinary Arabic text, silently degrading retrieval.

**Articles span pages.** Processing page by page would truncate any article crossing a
page break. The pipeline concatenates the document, records each page's character offset,
then maps each extracted article back to its page.

**Arabic ordinals are multi-word past ten.** A pattern matching a single word after
*المادة* found 20 articles out of 245 — it caught *المادة الأولى* but not
*المادة الحادية عشرة*.

Verification: 250 articles extracted = 245 numbered + 4 *مكرر* + 1 unexplained entry.
The count is checked against the last article's own number rather than assumed.

## Limitations

- **Scanned PDFs are not indexed.** They are detected and reported, not silently skipped.
  Arabic OCR on scanned official documents is a separate problem.
- **Source updates are manual.** The system does not monitor for amendments.
- **One extracted article out of 250 is unaccounted for** and has not been traced.
- **Single corpus.** Residency law is planned; multi-corpus scoping is designed but not built.
- **No interface.** Console only.
- **Not legal advice.** The system locates and cites text. It does not interpret it.

## Running it

Download the law PDF from the Ministry of Human Resources and place it at the path
configured in `Program.cs`.

Requires .NET 9, SQL Server 2022+, and two environment variables:

```
VOYAGE_API_KEY
ANTHROPIC_API_KEY
```

```bash
dotnet restore
dotnet run
```

The indexing block is commented out after the first run to avoid re-embedding on every
execution.

## Next

- A 30-question evaluation set with the expected article recorded for each, plus 10
  questions that must be refused
- Retrieval rate and citation accuracy as measured numbers
- Residency law as a second corpus, with retrieval rate measured before and after
- Chunk size comparison
- Model comparison (`voyage-4` vs `voyage-4-large`) on Arabic separation specifically
