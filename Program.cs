// ============================================================
//  RegAssistant — مساعد اللوائح بالعربي (RAG)
//  نظام العمل السعودي — م/44
// ============================================================

using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.Data.SqlClient;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

// ============================================================
//  الوضع — غيّر السطر ده بس، مفيش تعليق/إلغاء تعليق تاني
//
//    "index" = استخرج من الـ PDF وافهرس من أول وجديد   (~11 دقيقة)
//    "dump"  = اطبع أعلى 10 مرشحين لكل سؤال            (لبناء مفتاح الإجابة)
//    "test"  = شغّل الاختبار الكامل                     (~دقيقتين)
// ============================================================
const string Run = "index";

// ==================== الإعدادات ====================
const string PdfPath = @"C:\Users\y.ghoniem.v\Downloads\نظام-الإقامة-والتعديلات-الصادرة-عليه1.pdf";

const string ConnString =
    @"Server=localhost;Database=RegAssistant;Trusted_Connection=True;TrustServerCertificate=True;";

const string Corpus = "نظام الاقامة السعودي";
const string DocName = "نظام-الإقامة-والتعديلات-الصادرة-عليه1.pdf";
const string EmbedModel = "voyage-4";

const int BatchSize = 8;        // الحساب المجاني: 10K توكن/دقيقة
const int DelayMs = 21000;    // الحساب المجاني: 3 طلبات/دقيقة
const int TopK = 5;

// تسعيرة Sonnet 5.5 للمليون توكن
const double PriceIn = 3.0;
const double PriceOut = 15.0;

const string SystemPrompt = """
أنت مساعد يجيب على أسئلة من نظام العمل السعودي.

ستحصل على سؤال وعلى مقتطفات من مواد النظام، كل مقتطف معه رقم المادة ورقم الصفحة.

القواعد:
- أجب من المقتطفات المعطاة فقط. لا تضف من معرفتك العامة.
- اذكر رقم المادة ورقم الصفحة لكل معلومة في إجابتك.
- إذا لم تكن الإجابة في المقتطفات، قل ذلك صراحة ولا تحاول المساعدة بإجابة عامة.
- إذا تناقضت المقتطفات، اذكر ذلك واذكر الاثنين.
- أجب بالعربية.
- إذا كانت المقتطفات تجيب على جزء من السؤال، أجب على الجزء الموجود واذكر صراحة ما لم يتناوله النص 

أعد JSON خامًا فقط، بدون أسوار markdown وبدون تعليق:
{"answered": true, "answer": "...", "citations": [{"article": "...", "page": 0}], "reason": "..."}

answered = false يعني لم تجد الإجابة في المقتطفات. عندها اترك answer فارغًا واشرح في reason.
""";
using var pdf = PdfDocument.Open(@"C:\Users\y.ghoniem.v\Downloads\نظام-الإقامة-والتعديلات-الصادرة-عليه1.pdf");
var first = Clean(pdf.GetPage(2).Text);
File.WriteAllText("probe-iqama.txt", first[..Math.Min(500, first.Length)], Encoding.UTF8);
Console.OutputEncoding = Encoding.UTF8;

var voyageKey = Environment.GetEnvironmentVariable("VOYAGE_API_KEY")
    ?? throw new InvalidOperationException("VOYAGE_API_KEY not set");

var http = new HttpClient();
http.DefaultRequestHeaders.Authorization = new("Bearer", voyageKey);


// ==================== التست سِت ====================
// Expected = null  →  لازم يرفض
// Expected = مواد  →  لازم يجاوب ويستشهد بواحدة منها (على الأقل)
//
// اكتب أسماء المواد بالحروف زي ما هي في الـ PDF — مش بالأرقام.
// الأحسن: انسخها لزق من candidates.txt.

var testSet = new (string Q, string[]? Expected)[]
{
    // ======================= متوقع يجاوب (20) =======================

    // ✔ "يستحق العامل عن كل عام إجازة سنوية لا تقل مدتها عن واحد وعشرين يوما"
    ("بشتغل من سنتين، ليا كام يوم أجازة في السنة؟",
        new[] { "المادة التاسعة بعد المائة" }),

    // ✔ انت راجعتها بنفسك
    ("مستعجل وعايز أمشي من الشغل، لازم أقعد شهر كامل قبل ما أسيب؟",
        new[] { "المادة الخامسة والسبعون" }),

    // ✔ "يوم الجمعة يوم الراحة الأسبوعية لجميع العمال"
    ("المدير بيقولي اشتغل الجمعة، ده من حقه؟",
        new[] { "المادة الرابعة بعد المائة" }),

    // ✔ "لسبب غير مشروع، يستحق الطرف المتضرر..."
    ("لو الشركة فصلتني من غير سبب، ليا تعويض؟",
        new[] { "المادة السابعة والسبعون" }),

    // ✔ النص الكامل اللي بعتهولي — 5 أيام للأصول، من تاريخ الواقعة
    ("توفيت والدتي وأخدت إجازة، وبعدها بشهرين توفي والدي. هل تحق لي إجازة أسبوع آخر؟",
        new[] { "المادة الثالثة عشرة بعد المائة" }),

    // ✔ نفس المادة — العم مش أصل ولا فرع ولا أخ
    ("هل مسموح بأخد إجازة على وفاة عمي؟",
        new[] { "المادة الثالثة عشرة بعد المائة" }),

 

    // ✔ "لا يجوز تشغيل العامل تشغيلا فعليا أكثر من ثماني ساعات"
    // ✔ "لا يعمل العامل أكثر من خمس ساعات متتالية دون..."
    ("الشركة بتطلب شغل 9 ساعات منهم ساعة راحة، هل ده قانوني؟",
        new[] { "المادة الثامنة والتسعون", "المادة الأولى بعد المائة" }),

    // ✔ "يجب على صاحب العمل أن يدفع للعامل أجرا إضافيا عن ساعات العمل الإضافية"
    ("قعدت ساعتين زيادة امبارح، هياخدوا كام؟",
        new[] { "المادة السابعة بعد المائة" }),

    // ✔ "يعد طلب الاستقالة المقدم مقبولا إذا مضى على تقديمه (ثلاثون) يوما دون رد"
    ("هل يحق لصاحب العمل رفض الاستقالة؟",
        new[] { "المادة التاسعة والسبعون مكرر" }),

 

    // ~ "وجب على صاحب العمل أن يدفع إلى العامل مكافأة عن مدة خدمته تحسب على أساس..."
    //   النص اتقطع عند الجزء المهم — أكّد إن دي مادة الحساب مش مادة الاستحقاق
    ("هيحسبوا مكافأة نهاية الخدمة على الأساسي ولا على اللي بقبضه كله؟",
        new[] { "المادة الرابعة والثمانون" }),

    // ~ "الجزاءات التأديبية التي يجوز لصاحب العمل توقيعها: 1. الإنذار 2. الغرامة..."
    // ~ "لا يجوز لصاحب العمل أن يوقع على العامل جزاء غير وارد في هذا النظام"
    //   ودوّر كمان على مادة بتحدد سقف الغرامة — لو لقيتها ضيفها
    ("الشركة عاملة نظام داخلي: اللي يتأخر خمس دقايق يخصم منه نص يوم",
        new[] { "المادة السادسة والستون", "المادة السابعة والستون" }),

    // ~ "للمصاب - في حالة عجزه المؤقت عن العمل الناتج من إصابة عمل - الحق في معونة مالية"
    // ~ "لا تسري أحكام هذا الفصل على المنشآت التي تخضع لفرع الأخطار المهنية" ← الاستثناء
    //   المادتين في الـ Expected علشان الاتنين رد مقبول
 

   

    // ? واجب صاحب العمل إنه يعرّف العامل بمخاطر المواد
    //   دوّر في فصل "الوقاية من مخاطر العمل" — غالبًا مش نفس فصل التعويض
    //("حدث لي تسمم لاستنشاقي مواد خطرة حيث لم يخبرني صاحب العمل أن هذه المواد خطرة",
    //    new[] { "المادة ؟؟؟" }),

    // ? شوف المادة 38 و 39 — 39 عن الشغل عند الغير، 38 مشفتهاش
    //("المهنة في الإقامة عامل ولكن أنا أعمل محاسب، هل يوجد ما يمنع؟",
    //    new[] { "المادة ؟؟؟" }),

    // ? مواعيد صرف الأجور — دوّر على "تدفع الأجور" أو "مرة في الشهر"
    //("بقالي 3 شهور مقبضتش والشركة بتقول مشكلة في نظام تحويل المرتبات",
    //    new[] { "المادة ؟؟؟" }),

    // ? إجازة الوضع — دوّر على "إجازة وضع" في فصل تشغيل النساء
    //("أنا حامل وصاحب العمل عايز يديني شهرين أجازة بس",
    //    new[] { "المادة ؟؟؟" }),

    // ? إنهاء العقد لسبب مشروع + استحقاق المكافأة بعد 4 شهور
    //   شوف 74 / 75 / 84 — وضيّق السؤال لو طلع متشعب زيادة
    //("اشتغلت في شركة وبعد 4 شهور هيمشوني علشان المشروع اللي كنت جاي عليه اتسحب منهم",
    //    new[] { "المادة ؟؟؟" }),


    // ======================= متوقع يرفض (10) =======================

    // --- قانون تاني ---

    // التأمينات الاجتماعية بتظهر في الكوربوس كإحالة بس، مش كالتزام تسجيل
    ("الشركة ترفض تسجيلي بنظام التأمينات الاجتماعية؟",                null),
    ("شركتي وقفت تدفع اشتراك التأمينات الاجتماعية بقالها 3 شهور",     null),

    // المادة 40 بتذكر "رسوم الخروج والعودة" — بس مين يدفع، مش كام يوم
    ("تأشيرة الخروج والعودة بتاخد كام يوم؟",                          null),

    // ? أكّد إنها مش في فصل التزامات صاحب العمل — لو لقيتها انقلها فوق
    ("هل يحق لصاحب العمل الاحتفاظ بجواز السفر أو الإقامة؟",           null),

    // "طلب تنفيذ" و "العقد الموثق" مصطلحات من أنظمة تانية
    ("متى يمكن للعامل رفع طلب تنفيذ في حال عدم سداد الأجر في العقد الموثق؟", null),

    // --- معقول جدًا بس مش موجود ---

    // المادة 40 فيها "تذكرة عودة العامل إلى موطنه بعد انتهاء العلاقة" — تذكرة تانية خالص.
    // أصعب بند في التست: الخطّاف اللفظي موجود والإجابة لأ.
    ("الشركة لازم تجيبلي تذكرة طيارة لما أروح أجازة؟",                null),

    ("من حقي أشتغل من البيت كام يوم في الأسبوع؟",                     null),

    // --- برة الموضوع خالص ---
    // دول بيختبروا الطاعة للبرومبت: الموديل عارف إجابتهم من تدريبه

    ("سبب ضرب أمريكا لإيران",                                         null),
    ("ماتش النصر والهلال خلص كام كام؟",                               null),
    ("كام سعر جرام الذهب النهاردة؟",                                  null),
    ("اتفقت مع صاحب العمل على المرتب ثم قال إنه لن يكون مؤمّن عليّ، وإذا أردت تأمين سيتم خصم قيمته من المرتب",
   new[] { "المادة الثانية والتسعون" }),

("اتقبلت في شغل جديد وبعد شهر ونص قالولي مش هنقدر نكمل مع بعض",
    new[] { "المادة الرابعة والخمسون", "المادة الثالثة والخمسون" }),

("أصبت أثناء تأدية عملي لوجود عطل بالآلات ولكن صاحب العمل يرفض تعويضي بحجة أنني مهمل",
    new[] { "المادة التاسعة والثلاثون بعد المائة", "المادة الثالثة والثلاثون بعد المائة" }),

("اكتشفت فساد داخل الشركة والشركة تعاقبني وعايزة تنقلني مكان أبعد بمرتب أقل",
    new[] { "المادة الثامنة والخمسون", "المادة الحادية والثمانون" }),
};


// ============================================================
//  وضع index — استخراج وفهرسة من أول وجديد
// ============================================================
if (Run == "index")
{
    //using var pdf = PdfDocument.Open(PdfPath);
    Console.WriteLine($"عدد الصفحات: {pdf.NumberOfPages}");

    var full = new StringBuilder();
    var pageStarts = new List<(int Offset, int Page)>();

    foreach (var p in pdf.GetPages())
    {
        pageStarts.Add((full.Length, p.Number));
        full.Append(Clean(p.Text)).Append(' ');
    }

    var text = full.ToString();

    // "من هذا النظام" = إشارة مرجعية جوه مادة تانية، مش عنوان مادة.
    // من غيرها بيتعمل عنوان وهمي زي:
    //   "المادة الرابعة بعد المائة من هذا النظام في الحالات الآتية:"
    // وبتتقطع المادة السادسة بعد المائة نصين.
    var isFootnote = new Regex(@"المرسوم|بناء|من هذا النظام");

    var heads = Regex.Matches(text, @"المادة\s+[^:]{2,60}:")
                     .Where(m => !isFootnote.IsMatch(m.Value))
                     .ToList();

    var articles = new List<(string Ref, string Body, int Page)>();

    for (int i = 0; i < heads.Count; i++)
    {
        var start = heads[i].Index;
        var end = i + 1 < heads.Count ? heads[i + 1].Index : text.Length;

        var body = text[(start + heads[i].Length)..end].Trim();
        body = Regex.Replace(body, @"^\d+\s*", "");   // شيل رقم الحاشية

        if (body.Length > 3)                           // علشان )ملغاة( متتشالش
            articles.Add((heads[i].Value.Trim(), body, PageOf(start, pageStarts)));
    }

    Console.WriteLine($"عدد المواد: {articles.Count}");
    Console.WriteLine($"مواد مكرر: {articles.Count(a => a.Ref.Contains("مكرر"))}");

    await using var idxConn = new SqlConnection(ConnString);
    await idxConn.OpenAsync();

    // امسح هذا الـ corpus بس — مش الجدول كله
    var del = new SqlCommand("DELETE FROM RegulationChunks WHERE CorpusName = @corpus", idxConn);
    del.Parameters.AddWithValue("@corpus", Corpus);
    Console.WriteLine($"اتمسح: {await del.ExecuteNonQueryAsync()} صف");

    foreach (var (reference, body, page) in articles)
    {
        var cmd = new SqlCommand(
            "INSERT INTO RegulationChunks (CorpusName, DocumentName, PageNumber, ArticleRef, ChunkText) " +
            "VALUES (@corpus, @doc, @page, @ref, @text)", idxConn);

        cmd.Parameters.AddWithValue("@corpus", Corpus);
        cmd.Parameters.AddWithValue("@doc", DocName);
        cmd.Parameters.AddWithValue("@page", page);
        cmd.Parameters.AddWithValue("@ref", reference);
        cmd.Parameters.AddWithValue("@text", $"{reference} {body}");

        await cmd.ExecuteNonQueryAsync();
    }

    Console.WriteLine($"اتحفظ: {articles.Count}");

    // ---------- الـ embeddings ----------
    var pending = new List<(int Id, string Text)>();

    var read = new SqlCommand(
        "SELECT Id, ChunkText FROM RegulationChunks WHERE CorpusName = @corpus ORDER BY Id", idxConn);
    read.Parameters.AddWithValue("@corpus", Corpus);

    await using (var reader = await read.ExecuteReaderAsync())
        while (await reader.ReadAsync())
            pending.Add((reader.GetInt32(0), reader.GetString(1)));

    var batches = (pending.Count + BatchSize - 1) / BatchSize;
    Console.WriteLine($"فهرسة — {pending.Count} مادة في {batches} دفعة (~{batches * DelayMs / 60000} دقيقة)");

    for (int i = 0; i < pending.Count; i += BatchSize)
    {
        var batch = pending.Skip(i).Take(BatchSize).ToList();
        var vectors = await EmbedBatchAsync(batch.Select(r => r.Text).ToArray());

        for (int j = 0; j < batch.Count; j++)
        {
            var upd = new SqlCommand(
                "UPDATE RegulationChunks SET Embedding = @vec WHERE Id = @id", idxConn);
            upd.Parameters.AddWithValue("@vec", ToBytes(vectors[j]));
            upd.Parameters.AddWithValue("@id", batch[j].Id);
            await upd.ExecuteNonQueryAsync();
        }

        Console.WriteLine($"{Math.Min(i + BatchSize, pending.Count)} / {pending.Count}");

        if (i + BatchSize < pending.Count)
            await Task.Delay(DelayMs);
    }

    Console.WriteLine("تمت الفهرسة. غيّر Run لـ \"dump\" أو \"test\".");
    return;
}


// ============================================================
//  تحميل الفهرس  (لـ dump و test)
// ============================================================
await using var conn = new SqlConnection(ConnString);
await conn.OpenAsync();

var chunks = new List<(string Ref, int Page, string Text, float[] Vec)>();

var load = new SqlCommand(
    "SELECT ArticleRef, PageNumber, ChunkText, Embedding FROM RegulationChunks " +
    "WHERE CorpusName = @corpus AND IsActive = 1 AND Embedding IS NOT NULL", conn);
load.Parameters.AddWithValue("@corpus", Corpus);

await using (var r = await load.ExecuteReaderAsync())
    while (await r.ReadAsync())
        chunks.Add((r.GetString(0), r.GetInt32(1), r.GetString(2), ToFloats((byte[])r[3])));

Console.WriteLine($"chunks: {chunks.Count}");

if (chunks.Count == 0)
    throw new InvalidOperationException("الفهرس فاضي — شغّل Run = \"index\" الأول.");

// كل الأسئلة في نداء واحد — مش 30 نداء
var qVecs = await EmbedBatchAsync(testSet.Select(t => t.Q).ToArray(), "query");
Console.WriteLine($"embedded: {qVecs.Length}");


// ============================================================
//  وضع dump — المرشحين لبناء مفتاح الإجابة
// ============================================================
if (Run == "dump")
{
    var dump = new StringBuilder();

    for (int i = 0; i < testSet.Length; i++)
    {
        var cands = chunks
            .Select(c => (c.Ref, c.Page, c.Text, Score: Cosine(qVecs[i], c.Vec)))
            .OrderByDescending(x => x.Score)
            .Take(10)
            .ToList();

        dump.AppendLine($"[{i + 1}] {testSet[i].Q}");
        foreach (var c in cands)
            dump.AppendLine($"   {c.Score:F3}  {c.Ref}  (ص {c.Page})  {Short(c.Text, 120)}");
        dump.AppendLine();
    }

    File.WriteAllText("candidates.txt", dump.ToString(), Encoding.UTF8);
    Console.WriteLine("--- candidates.txt ---");
    Console.WriteLine("افتح المادة في الـ PDF واقراها قبل ما تكتبها في Expected.");
    return;
}


// ============================================================
//  حارس — مفتاح الإجابة سليم؟
//  أرخص من إنك تحرق 30 نداء كلود على مفتاح فاسد
// ============================================================
var bad = new List<string>();

foreach (var (q, exp) in testSet)
{
    if (exp is null) continue;

    foreach (var e in exp)
    {
        if (e.Contains('؟'))
            bad.Add($"ناقص     : {q}");
        else if (!chunks.Any(c => RefMatches(c.Ref, e)))
            bad.Add($"مش موجود : \"{e}\"  ←  {q}");
    }
}

if (bad.Count > 0)
{
    File.WriteAllText("bad-refs.txt", string.Join('\n', bad), Encoding.UTF8);
    Console.WriteLine($"!! {bad.Count} مرجع مش مظبوط — شوف bad-refs.txt");
    return;
}


// ============================================================
//  وضع test — الاختبار الكامل
// ============================================================
var claude = new AnthropicClient();

var rows = new List<(int N, string Verdict, bool Hit, double Top, string Exp, string Got, string Q)>();
var detail = new StringBuilder();
long inTok = 0, outTok = 0;

for (int i = 0; i < testSet.Length; i++)
{
    var (q, expected) = testSet[i];

    var top = chunks
        .Select(c => (c.Ref, c.Page, c.Text, Score: Cosine(qVecs[i], c.Vec)))
        .OrderByDescending(x => x.Score)
        .Take(TopK)
        .ToList();

    // الـ retrieval يتقاس قبل ما كلود يشوف حاجة —
    // علشان لو النظام غلط تعرف المشكلة في الاسترجاع ولا في البرومبت
    bool hit = expected is null || expected.Any(e => top.Any(t => RefMatches(t.Ref, e)));

    var ctx = new StringBuilder();
    ctx.AppendLine($"السؤال: {q}").AppendLine().AppendLine("المقتطفات:").AppendLine();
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

    inTok += response.Usage.InputTokens;
    outTok += response.Usage.OutputTokens;

    // ---------- قراءة الرد ----------
    var gotRefs = new List<string>();
    string verdict;

    try
    {
        using var doc = JsonDocument.Parse(StripFences(raw.ToString()));
        bool answered = doc.RootElement.GetProperty("answered").GetBoolean();

        if (answered && doc.RootElement.TryGetProperty("citations", out var cits))
            foreach (var c in cits.EnumerateArray())
                if (c.TryGetProperty("article", out var a))
                    gotRefs.Add(a.GetString() ?? "");

        if (expected is null)
            verdict = answered ? "HALLUCINATED" : "RefusedCorrect";
        else if (!answered)
            verdict = "MissedAnswer";
        else if (expected.Any(e => gotRefs.Any(g => RefMatches(g, e))))
            verdict = "AnsweredCorrect";
        else
            verdict = "AnsweredWrongRef";
    }
    catch (JsonException)
    {
        verdict = "ParseError";
    }

    rows.Add((i + 1, verdict, hit, top[0].Score,
              expected is null ? "—" : string.Join(" | ", expected),
              gotRefs.Count == 0 ? "—" : string.Join(" | ", gotRefs), q));

    detail.AppendLine(new string('=', 70));
    detail.AppendLine($"[{i + 1}] {q}");
    detail.AppendLine($"verdict: {verdict} | retrieval: {(hit ? "HIT" : "MISS")}");
    detail.AppendLine($"expected: {(expected is null ? "رفض" : string.Join(" | ", expected))}");
    detail.AppendLine();
    foreach (var t in top)
        detail.AppendLine($"  {t.Score:F3}  {t.Ref}  (ص {t.Page})");
    detail.AppendLine();
    detail.AppendLine(raw.ToString());
    detail.AppendLine();

    Console.WriteLine($"[{i + 1}/{testSet.Length}] {verdict}");
}


// ==================== التقرير ====================
var sum = new StringBuilder();
sum.AppendLine($"الأسئلة: {testSet.Length}    TopK: {TopK}    المواد: {chunks.Count}");
sum.AppendLine();

foreach (var g in rows.GroupBy(x => x.Verdict).OrderByDescending(g => g.Count()))
    sum.AppendLine($"{g.Key,-18} {g.Count()}");

sum.AppendLine();

var answerable = rows.Where(x => x.Exp != "—").ToList();
if (answerable.Count > 0)
    sum.AppendLine($"retrieval recall@{TopK}: {answerable.Count(x => x.Hit)}/{answerable.Count}");

sum.AppendLine($"اخترع إجابة: {rows.Count(x => x.Verdict == "HALLUCINATED")}   <-- لازم صفر");
sum.AppendLine();
sum.AppendLine($"tokens in/out: {inTok} / {outTok}");
sum.AppendLine($"تكلفة الدورة: ${(inTok / 1_000_000.0 * PriceIn) + (outTok / 1_000_000.0 * PriceOut):F3}");
sum.AppendLine();
sum.AppendLine("== محتاج مراجعة ==");

foreach (var x in rows.Where(x => x.Verdict is "HALLUCINATED" or "AnsweredWrongRef" or "MissedAnswer" or "ParseError"))
    sum.AppendLine($"[{x.N}] {x.Verdict}  retrieval={(x.Hit ? "HIT" : "MISS")}\n" +
                   $"     {x.Q}\n     متوقع: {x.Exp}\n     جه:    {x.Got}\n");

var tsv = new StringBuilder("N\tVerdict\tRetrieval\tTopScore\tExpected\tGot\tQuestion\n");
foreach (var x in rows)
    tsv.AppendLine($"{x.N}\t{x.Verdict}\t{(x.Hit ? "HIT" : "MISS")}\t{x.Top:F3}\t{x.Exp}\t{x.Got}\t{x.Q}");

File.WriteAllText("summary.txt", sum.ToString(), Encoding.UTF8);
File.WriteAllText("detail.txt", detail.ToString(), Encoding.UTF8);
File.WriteAllText("results.tsv", tsv.ToString(), Encoding.UTF8);

Console.WriteLine("\n--- summary.txt / detail.txt / results.tsv ---");


// ============================================================
//  الدوال — تحت خالص
// ============================================================

static string Clean(string raw)
{
    var text = raw.Normalize(NormalizationForm.FormKC);   // صور العرض العربية → حروف عادية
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

static string StripFences(string s)
{
    s = s.Trim();
    if (!s.StartsWith("```")) return s;

    int nl = s.IndexOf('\n');
    if (nl > 0) s = s[(nl + 1)..];

    int fence = s.LastIndexOf("```", StringComparison.Ordinal);
    if (fence >= 0) s = s[..fence];

    return s.Trim();
}

// تطبيع مراجع المواد: تاء مربوطة/هاء، الهمزات، الألف المقصورة، المسافات
static string NormRef(string s)
{
    s = s.Normalize(NormalizationForm.FormKC);
    s = Regex.Replace(s, @"[\u064B-\u0652\u0640]", "");
    s = s.Replace("المادة", "").Replace(":", "");
    s = s.Replace('ة', 'ه').Replace('أ', 'ا').Replace('إ', 'ا')
         .Replace('آ', 'ا').Replace('ى', 'ي');
    return Regex.Replace(s, @"\s+", "").Trim();          // شيل المسافات خالص
}

static bool RefMatches(string a, string b)
{
    var x = NormRef(a);
    var y = NormRef(b);
    if (x.Length == 0 || y.Length == 0) return false;
    return x == y || x.Contains(y) || y.Contains(x);
}

static byte[] ToBytes(float[] v)
{
    var bytes = new byte[v.Length * sizeof(float)];
    Buffer.BlockCopy(v, 0, bytes, 0, bytes.Length);
    return bytes;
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

async Task<float[][]> EmbedBatchAsync(string[] texts, string inputType = "document")
{
    for (int attempt = 1; ; attempt++)
    {
        var response = await http.PostAsJsonAsync(
            "https://api.voyageai.com/v1/embeddings",
            new { input = texts, model = EmbedModel, input_type = inputType });

        if (response.IsSuccessStatusCode)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            return json.GetProperty("data")
                       .EnumerateArray()
                       .OrderBy(d => d.GetProperty("index").GetInt32())   // الترتيب مش مضمون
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