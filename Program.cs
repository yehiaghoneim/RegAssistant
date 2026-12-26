using Microsoft.Data.SqlClient;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using Anthropic;
using Anthropic.Models.Messages;



Console.OutputEncoding = Encoding.UTF8;

// ========== الإعدادات ==========
const string SystemPrompt = """
أنت مساعد يجيب على أسئلة من نظام العمل السعودي.

ستحصل على سؤال وعلى مقتطفات من مواد النظام، كل مقتطف معه رقم المادة ورقم الصفحة.

القواعد:
- أجب من المقتطفات المعطاة فقط. لا تضف من معرفتك العامة.
- اذكر رقم المادة ورقم الصفحة لكل معلومة في إجابتك.
- إذا لم تكن الإجابة في المقتطفات، قل ذلك صراحة ولا تحاول المساعدة بإجابة عامة.
- إذا تناقضت المقتطفات، اذكر ذلك واذكر الاثنين.
- أجب بالعربية.

أعد JSON خامًا فقط، بدون أسوار markdown وبدون تعليق:
{"answered": true, "answer": "...", "citations": [{"article": "...", "page": 0}], "reason": "..."}

answered = false يعني لم تجد الإجابة في المقتطفات. عندها اترك answer فارغًا واشرح في reason.
""";
var pdfPath = @"C:\Users\y.ghoniem.v\Downloads\labor-law.pdf";

const string ConnString =
    @"Server=localhost;Database=RegAssistant;Trusted_Connection=True;TrustServerCertificate=True;";

const string EmbedModel = "voyage-4";
const int BatchSize = 8;       // الحساب المجاني: 10K توكن/دقيقة
const int DelayMs = 21000;   // الحساب المجاني: 3 طلبات/دقيقة

var voyageKey = Environment.GetEnvironmentVariable("VOYAGE_API_KEY")
    ?? throw new InvalidOperationException("VOYAGE_API_KEY not set");

var http = new HttpClient();
http.DefaultRequestHeaders.Authorization = new("Bearer", voyageKey);

// ========== 1. استخراج النص ==========

using var pdf = PdfDocument.Open(pdfPath);
Console.WriteLine($"عدد الصفحات: {pdf.NumberOfPages}");

var full = new StringBuilder();
var pageStarts = new List<(int Offset, int Page)>();

foreach (var p in pdf.GetPages())
{
    pageStarts.Add((full.Length, p.Number));
    full.Append(Clean(p.Text)).Append(' ');
}

var text = full.ToString();

// ========== 2. التقطيع عند المواد ==========

var isFootnote = new Regex(@"المرسوم|بناء");

var heads = Regex.Matches(text, @"المادة\s+[^:]{2,60}:")
                 .Where(m => !isFootnote.IsMatch(m.Value))
                 .ToList();

var articles = new List<(string Ref, string Body, int Page)>();

for (int i = 0; i < heads.Count; i++)
{
    var start = heads[i].Index;
    var end = i + 1 < heads.Count ? heads[i + 1].Index : text.Length;

    var body = text[(start + heads[i].Length)..end].Trim();
    body = Regex.Replace(body, @"^\d+\s*", "");

    if (body.Length > 3)
        articles.Add((heads[i].Value.Trim(), body, PageOf(start, pageStarts)));
}

Console.WriteLine($"عدد المواد: {articles.Count}");
Console.WriteLine($"مواد مكرر: {articles.Count(a => a.Ref.Contains("مكرر"))}");

// ========== 3. الحفظ في SQL ==========

await using var conn = new SqlConnection(ConnString);
await conn.OpenAsync();

//await new SqlCommand("DELETE FROM RegulationChunks", conn).ExecuteNonQueryAsync();

//foreach (var (reference, body, page) in articles)
//{
//    var cmd = new SqlCommand(
//        "INSERT INTO RegulationChunks (CorpusName, DocumentName, PageNumber, ArticleRef, ChunkText) " +
//        "VALUES (@corpus, @doc, @page, @ref, @text)", conn);

//    cmd.Parameters.AddWithValue("@corpus", "نظام العمل السعودي");
//    cmd.Parameters.AddWithValue("@doc", "labor-law.pdf");
//    cmd.Parameters.AddWithValue("@page", page);
//    cmd.Parameters.AddWithValue("@ref", reference);
//    cmd.Parameters.AddWithValue("@text", $"{reference} {body}");

//    await cmd.ExecuteNonQueryAsync();
//}

//Console.WriteLine($"تم الحفظ: {articles.Count}");

//// ========== 4. الـ embeddings ==========

//var rows = new List<(int Id, string Text)>();

//var read = new SqlCommand("SELECT Id, ChunkText FROM RegulationChunks ORDER BY Id", conn);
//await using (var reader = await read.ExecuteReaderAsync())
//    while (await reader.ReadAsync())
//        rows.Add((reader.GetInt32(0), reader.GetString(1)));

//var batches = (rows.Count + BatchSize - 1) / BatchSize;
//Console.WriteLine($"بدء الفهرسة — {rows.Count} مادة في {batches} دفعة (~{batches * DelayMs / 60000} دقيقة)");

//for (int i = 0; i < rows.Count; i += BatchSize)
//{
//    var batch = rows.Skip(i).Take(BatchSize).ToList();
//    var vectors = await EmbedBatchAsync(batch.Select(r => r.Text).ToArray());

//    for (int j = 0; j < batch.Count; j++)
//    {
//        var upd = new SqlCommand(
//            "UPDATE RegulationChunks SET Embedding = @vec WHERE Id = @id", conn);
//        upd.Parameters.AddWithValue("@vec", ToBytes(vectors[j]));
//        upd.Parameters.AddWithValue("@id", batch[j].Id);
//        await upd.ExecuteNonQueryAsync();
//    }

//    Console.WriteLine($"{Math.Min(i + BatchSize, rows.Count)} / {rows.Count}");

//    if (i + BatchSize < rows.Count)
//        await Task.Delay(DelayMs);
//}

//Console.WriteLine("تمت الفهرسة.");
var chunks = new List<(string Ref, int Page, string Text, float[] Vec)>();

var q = new SqlCommand(
    "SELECT ArticleRef, PageNumber, ChunkText, Embedding FROM RegulationChunks " +
    "WHERE IsActive = 1 AND Embedding IS NOT NULL", conn);

await using (var r = await q.ExecuteReaderAsync())
    while (await r.ReadAsync())
        chunks.Add((r.GetString(0), r.GetInt32(1), r.GetString(2), ToFloats((byte[])r[3])));

Console.WriteLine($"محمّل: {chunks.Count} مادة");

string[] questions =
[
    "ما مدة إجازة الوضع للعاملة؟",          // موجود — لازم يجاوب
    "كم سعر الدولار اليوم؟",                 // برّه خالص — لازم يرفض
    "ما عقوبة التستر التجاري؟",              // نظام تاني — لازم يرفض
    "هل يحق للعامل الحصول على سيارة شركة؟"   // معقول بس مش في النظام — أصعب رفض
];
var claude = new AnthropicClient();
var report = new StringBuilder();

foreach (var question in questions)
{
    var qVec = (await EmbedBatchAsync([question], "query"))[0];

    var top = chunks
        .Select(c => (c.Ref, c.Page, c.Text, Score: Cosine(qVec, c.Vec)))
        .OrderByDescending(x => x.Score)
        .Take(5)
        .ToList();

    var ctx = new StringBuilder();
    ctx.AppendLine($"السؤال: {question}").AppendLine().AppendLine("المقتطفات:").AppendLine();
    foreach (var t in top)
        ctx.AppendLine($"--- {t.Ref} (صفحة {t.Page}) ---").AppendLine(t.Text).AppendLine();

    var response = await claude.Messages.Create(new()
    {
        Model = Anthropic.Models.Messages.Model.ClaudeSonnet5_5,
        MaxTokens = 2048,
        System = SystemPrompt,
        Messages = [new UserMessageParam { Content = ctx.ToString() }]
    });

    var raw = new StringBuilder();
    foreach (var block in response.Content)
        if (block.TryPickText(out var tb)) raw.Append(tb.Text);

    report.AppendLine("=".PadRight(60, '='));
    report.AppendLine($"السؤال: {question}");
    report.AppendLine("--- أعلى 5 ---");
    foreach (var t in top)
        report.AppendLine($"[{t.Score:F3}] {t.Ref} (ص {t.Page})");
    report.AppendLine("--- الإجابة ---");
    report.AppendLine(raw.ToString());
    report.AppendLine($"توكنز: {response.Usage.InputTokens} / {response.Usage.OutputTokens}");
    report.AppendLine();

    Console.WriteLine($"تم: {question}");
    await Task.Delay(21000);
}

File.WriteAllText("report.txt", report.ToString(), Encoding.UTF8);
Console.WriteLine("saved to report.txt");
static string Clean(string raw)
{
    var text = raw.Normalize(NormalizationForm.FormKC);
    text = Regex.Replace(text, @"[\u064B-\u0652\u0640]", "");
    text = Regex.Replace(text, @"\s+", " ").Trim();
    return text;
}

static int PageOf(int offset, List<(int Offset, int Page)> pageStarts)
{
    var page = pageStarts[0].Page;
    foreach (var (start, number) in pageStarts)
    {
        if (start > offset) break;
        page = number;
    }
    return page;
}

static byte[] ToBytes(float[] v)
{
    var bytes = new byte[v.Length * sizeof(float)];
    Buffer.BlockCopy(v, 0, bytes, 0, bytes.Length);
    return bytes;
}

async Task<float[][]> EmbedBatchAsync(string[] texts, string inputType = "document")
{
    for (int attempt = 1; ; attempt++)
    {
        var response = await http.PostAsJsonAsync(
            "https://api.voyageai.com/v1/embeddings",
                new { input = texts, model = EmbedModel, input_type = inputType })   ;
        if (response.IsSuccessStatusCode)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            return json.GetProperty("data")
                       .EnumerateArray()
                       .OrderBy(d => d.GetProperty("index").GetInt32())
                       .Select(d => d.GetProperty("embedding")
                                     .EnumerateArray().Select(x => x.GetSingle()).ToArray())
                       .ToArray();
        }

        if ((int)response.StatusCode == 429 && attempt <= 5)
        {
            var wait = 20 * attempt;
            Console.WriteLine($"   429 — استنى {wait} ثانية (محاولة {attempt})");
            await Task.Delay(wait * 1000);
            continue;
        }

        throw new Exception($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }
}

static float[] ToFloats(byte[] bytes)
{
    var v = new float[bytes.Length / sizeof(float)];
    Buffer.BlockCopy(bytes, 0, v, 0, bytes.Length);
    return v;
}

static double Cosine(float[] a, float[] b)
{
    double dot = 0, magA = 0, magB = 0;
    for (int i = 0; i < a.Length; i++)
    {
        dot += a[i] * b[i];
        magA += a[i] * a[i];
        magB += b[i] * b[i];
    }
    return dot / (Math.Sqrt(magA) * Math.Sqrt(magB));
}

static string Short(string s, int n) => s.Length <= n ? s : s[..n] + "…";