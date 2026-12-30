using System.Diagnostics;
using System.Globalization;
using System.Net;
using MERSEL.Services.HtmlToPdf.Application.Interfaces;
using MERSEL.Services.HtmlToPdf.Application.Models;
using MERSEL.Services.HtmlToPdf.Infrastructure.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

namespace MERSEL.Services.HtmlToPdf.Infrastructure;

/// <summary>
/// Playwright (Chromium) tabanlı HTML → PDF dönüşüm servisi.
/// Tarayıcı örneği uygulama ömrü boyunca tekil tutulur (Singleton).
/// Her dönüşüm izolasyon için yeni bir tarayıcı bağlamı (context) oluşturur.
/// Aynı anda çalışan dönüşüm sayısı <see cref="MaxConcurrency"/> ile sınırlanır;
/// tarayıcı veya Playwright sürücüsü kapanırsa bir sonraki istekte yeniden başlatılır.
/// Sayfalar internete ulaşabilir, iç ağa ulaşamaz (<see cref="InternetGateway"/>).
/// </summary>
public sealed class PlaywrightPdfConverter : IHtmlToPdfConverter, IAsyncDisposable
{
    private readonly ILogger<PlaywrightPdfConverter> _logger;
    private readonly HtmlToPdfMetrics? _metrics;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _conversionLimiter;

    private IPlaywright? _playwright;
    private InternetGateway? _internetGateway;
    private IBrowser? _browser;
    private string? _userAgent;
    private bool _disposed;
    private static bool _browserInstalled;

    /// <summary>
    /// Tarayıcıyı kapatma ve sağlık yoklaması gibi yardımcı işlemlerin en uzun bekleme süresi.
    /// Yanıt vermeyen bir tarayıcı veya sürücü yüzünden kilidin süresiz tutulmasını önler.
    /// </summary>
    private static readonly TimeSpan BrowserOperationTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Dış kaynak isteklerinin User-Agent değerine eklenen, servisi tanıtan ad.
    /// </summary>
    private const string UserAgentProduct = "MerselHtmlToPdf/1.0";

    /// <summary>
    /// Dönüştürücüyü oluşturur. Tarayıcı ilk dönüşüm isteğinde başlatılır.
    /// </summary>
    /// <param name="logger">Logger</param>
    /// <param name="metrics">İsteğe bağlı metrik kaydedici</param>
    /// <param name="maxConcurrency">
    /// Aynı anda çalışabilecek en fazla dönüşüm sayısı. Verilmezse
    /// <c>HTMLTOPDF_MAX_CONCURRENCY</c> ortam değişkeni, o da yoksa işlemci sayısı kullanılır.
    /// </param>
    /// <param name="pageTimeoutMs">
    /// HTML yükleme gibi sayfa işlemlerinin en uzun süresi (milisaniye, <c>0</c> = sınırsız).
    /// Verilmezse <c>HTMLTOPDF_PAGE_TIMEOUT_MS</c> ortam değişkeni, o da yoksa Playwright varsayılanı (30 sn) kullanılır.
    /// </param>
    public PlaywrightPdfConverter(
        ILogger<PlaywrightPdfConverter> logger,
        HtmlToPdfMetrics? metrics = null,
        int? maxConcurrency = null,
        int? pageTimeoutMs = null)
    {
        _logger = logger;
        _metrics = metrics;
        MaxConcurrency = ResolveMaxConcurrency(maxConcurrency);
        PageTimeoutMs = ResolvePageTimeout(pageTimeoutMs);
        _conversionLimiter = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
    }

    /// <summary>
    /// Chromium tarayıcısının bağlı ve hazır olup olmadığını döner.
    /// Playwright sürücüsünün kapanmasını algılamaz; bunun için <see cref="IsBrowserResponsiveAsync"/> kullanılmalıdır.
    /// </summary>
    public bool IsBrowserConnected => _browser is { IsConnected: true };

    /// <summary>
    /// Tarayıcının en az bir kez başlatılıp başlatılmadığını döner.
    /// </summary>
    public bool IsBrowserStarted => _browser is not null;

    /// <summary>
    /// Aynı anda çalışabilecek en fazla dönüşüm sayısı. Sınırı aşan istekler sırada bekler.
    /// </summary>
    public int MaxConcurrency { get; }

    /// <summary>
    /// HTML yükleme (<c>SetContentAsync</c>), ağ bekleme ve sayfa içi betik çalıştırma gibi
    /// sayfa işlemlerinin en uzun süresi (milisaniye). <c>0</c> süre sınırını kaldırır.
    /// PDF oluşturma adımı (<c>PdfAsync</c>) ve <c>JavaScriptDelayMs</c> beklemesi bu süreden etkilenmez.
    /// </summary>
    public int PageTimeoutMs { get; }

    /// <summary>
    /// Sayfaların bağlanamayacağı adresler. Yalnızca testlerde değiştirilir: test sunucusu aynı makinededir.
    /// </summary>
    internal Func<IPAddress, bool> IsBlockedAddress { get; init; } = InternetGateway.IsInternal;

    private const string AutoInstallEnvVar = "PLAYWRIGHT_AUTO_INSTALL";
    private const string MaxConcurrencyEnvVar = "HTMLTOPDF_MAX_CONCURRENCY";
    private const string PageTimeoutEnvVar = "HTMLTOPDF_PAGE_TIMEOUT_MS";

    /// <summary>
    /// Playwright'ın varsayılan sayfa işlemi süresi (milisaniye).
    /// </summary>
    private const int DefaultPageTimeoutMs = 30_000;

    /// <summary>
    /// Chromium tarayıcısının yüklü olup olmadığını kontrol eder,
    /// yüklü değilse otomatik olarak indirir.
    /// Uygulama başlangıcında (Program.cs) çağrılması önerilir; fail-fast sağlar.
    /// Zaten yüklüyse hiçbir şey yapmaz (idempotent).
    /// <para>
    /// <c>PLAYWRIGHT_AUTO_INSTALL</c> ortam değişkeni ile kontrol edilir:
    /// <list type="bullet">
    ///   <item><c>true</c> (varsayılan): Chromium yoksa otomatik indirir</item>
    ///   <item><c>false</c>: İndirmeyi atlar, tarayıcının önceden yüklenmiş olduğunu varsayar</item>
    /// </list>
    /// </para>
    /// </summary>
    public static void EnsureBrowserInstalled(ILogger? logger = null)
    {
        if (_browserInstalled)
            return;

        var autoInstall = Environment.GetEnvironmentVariable(AutoInstallEnvVar) is not "false";

        if (!autoInstall)
        {
            logger?.LogInformation("Playwright otomatik kurulum devre dışı (PLAYWRIGHT_AUTO_INSTALL=false)");
            _browserInstalled = true;
            return;
        }

        logger?.LogInformation("Playwright Chromium tarayıcısı kontrol ediliyor...");

        var exitCode = Microsoft.Playwright.Program.Main(["install", "chromium"]);

        if (exitCode != 0)
            throw new InvalidOperationException(
                $"Playwright Chromium yüklemesi başarısız oldu (çıkış kodu: {exitCode}). " +
                "Lütfen ağ bağlantısını ve disk alanını kontrol edin.");

        _browserInstalled = true;
        logger?.LogInformation("Playwright Chromium tarayıcısı hazır");
    }

    /// <inheritdoc />
    public Task<byte[]> ConvertAsync(byte[] htmlContent, CancellationToken ct = default)
        => ConvertAsync(htmlContent, new PdfConvertOptions(), ct);

    /// <inheritdoc />
    public async Task<byte[]> ConvertAsync(byte[] htmlContent, PdfConvertOptions options, CancellationToken ct = default)
    {
        using var activity = HtmlToPdfMetrics.ActivitySource.StartActivity("ConvertSingle");
        await WaitForConversionSlotAsync(ct);
        _metrics?.IncrementActive();
        var sw = Stopwatch.StartNew();

        try
        {
            var pdfOptions = BuildPdfOptions(options);
            var pdfBytes = await RunInNewContextAsync(
                context => RenderSingleAsync(context, htmlContent, options, pdfOptions), ct);

            sw.Stop();
            _metrics?.RecordConversion("single", sw.Elapsed.TotalMilliseconds, pdfBytes.Length);
            activity?.SetTag("pdf.size", pdfBytes.Length);

            _logger.LogDebug("Tekli dönüşüm tamamlandı: {Sure}ms, {Boyut} byte",
                sw.Elapsed.TotalMilliseconds.ToString("F1"), pdfBytes.Length);

            return pdfBytes;
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            sw.Stop();
            activity?.SetStatus(ActivityStatusCode.Error, "İstek iptal edildi");
            _logger.LogWarning(ex, "Tekli PDF dönüşümü istek iptal edildiği için durduruldu ({Sure}ms)",
                sw.Elapsed.TotalMilliseconds.ToString("F1"));
            throw new OperationCanceledException("PDF dönüşümü iptal edildi.", ex, ct);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _metrics?.RecordError("single");
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.LogError(ex, "Tekli PDF dönüşümü başarısız oldu ({Sure}ms)", sw.Elapsed.TotalMilliseconds.ToString("F1"));
            throw;
        }
        finally
        {
            _metrics?.DecrementActive();
            _conversionLimiter.Release();
        }
    }

    /// <inheritdoc />
    public Task<byte[]> ConvertAndMergeAsync(IEnumerable<byte[]> htmlContents, CancellationToken ct = default)
        => ConvertAndMergeAsync(htmlContents, new PdfConvertOptions(), ct);

    /// <inheritdoc />
    public async Task<byte[]> ConvertAndMergeAsync(IEnumerable<byte[]> htmlContents, PdfConvertOptions options, CancellationToken ct = default)
    {
        var htmlList = htmlContents.ToList();

        if (htmlList.Count == 0)
            return [];

        if (htmlList.Count == 1)
            return await ConvertAsync(htmlList[0], options, ct);

        using var activity = HtmlToPdfMetrics.ActivitySource.StartActivity("ConvertAndMerge");
        activity?.SetTag("html.count", htmlList.Count);
        await WaitForConversionSlotAsync(ct);
        _metrics?.IncrementActive();
        var sw = Stopwatch.StartNew();

        try
        {
            var pdfOptions = BuildPdfOptions(options);
            var pdfBytesList = await RunInNewContextAsync(
                context => RenderEachAsync(context, htmlList, options, pdfOptions, ct), ct);

            var mergedPdf = MergePdfs(pdfBytesList);

            sw.Stop();
            _metrics?.RecordConversion("merge", sw.Elapsed.TotalMilliseconds, mergedPdf.Length);
            activity?.SetTag("pdf.size", mergedPdf.Length);

            _logger.LogDebug("Birleştirme dönüşümü tamamlandı: {Adet} HTML, {Sure}ms, {Boyut} byte",
                htmlList.Count, sw.Elapsed.TotalMilliseconds.ToString("F1"), mergedPdf.Length);

            return mergedPdf;
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            sw.Stop();
            activity?.SetStatus(ActivityStatusCode.Error, "İstek iptal edildi");
            _logger.LogWarning(ex, "PDF birleştirme dönüşümü istek iptal edildiği için durduruldu ({Adet} HTML, {Sure}ms)",
                htmlList.Count, sw.Elapsed.TotalMilliseconds.ToString("F1"));
            throw new OperationCanceledException("PDF dönüşümü iptal edildi.", ex, ct);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _metrics?.RecordError("merge");
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.LogError(ex, "PDF birleştirme dönüşümü başarısız oldu ({Adet} HTML, {Sure}ms)",
                htmlList.Count, sw.Elapsed.TotalMilliseconds.ToString("F1"));
            throw;
        }
        finally
        {
            _metrics?.DecrementActive();
            _conversionLimiter.Release();
        }
    }

    // ── Sayfa Render ────────────────────────────────────────────────

    /// <summary>
    /// Tek bir HTML belgesini verilen bağlamda PDF'e dönüştürür.
    /// </summary>
    private async Task<byte[]> RenderSingleAsync(
        IBrowserContext context, byte[] htmlContent, PdfConvertOptions options, PagePdfOptions pdfOptions)
    {
        var page = await context.NewPageAsync();

        await LoadHtmlAsync(page, htmlContent, options);

        if (options.SmartShrinking)
            await ApplySmartShrinkingAsync(page, options, pdfOptions);

        var pdfBytes = await page.PdfAsync(pdfOptions);
        await page.CloseAsync();

        return pdfBytes;
    }

    /// <summary>
    /// HTML belgelerini aynı bağlamda sırayla PDF'e dönüştürür; birleştirme için kullanılır.
    /// </summary>
    private async Task<List<byte[]>> RenderEachAsync(
        IBrowserContext context, List<byte[]> htmlList, PdfConvertOptions options, PagePdfOptions pdfOptions,
        CancellationToken ct)
    {
        var pdfBytesList = new List<byte[]>(htmlList.Count);

        foreach (var htmlContent in htmlList)
        {
            ct.ThrowIfCancellationRequested();

            var page = await context.NewPageAsync();
            await LoadHtmlAsync(page, htmlContent, options);

            // Her belge farklı genişlikte olabileceği için her seferinde ölçülür
            if (options.SmartShrinking)
            {
                var pagePdfOptions = BuildPdfOptions(options);
                await ApplySmartShrinkingAsync(page, options, pagePdfOptions);
                pdfBytesList.Add(await page.PdfAsync(pagePdfOptions));
            }
            else
            {
                pdfBytesList.Add(await page.PdfAsync(pdfOptions));
            }

            await page.CloseAsync();
        }

        return pdfBytesList;
    }

    // ── HTML Yükleme (JavaScript delay + network idle desteği) ──────

    /// <summary>
    /// HTML içeriğini sayfaya yükler. Options'a göre ek bekleme uygular:
    /// - WaitForNetworkIdle: tüm ağ istekleri tamamlanana kadar bekler
    /// - JavaScriptDelayMs: ek sabit bekleme süresi uygular
    /// </summary>
    private static async Task LoadHtmlAsync(IPage page, byte[] htmlContent, PdfConvertOptions options)
    {
        var html = System.Text.Encoding.UTF8.GetString(htmlContent);

        // WaitForNetworkIdle ise "networkidle" bekleme stratejisi kullan
        var waitUntil = options.WaitForNetworkIdle
            ? WaitUntilState.NetworkIdle
            : WaitUntilState.Load;

        await page.SetContentAsync(html, new PageSetContentOptions { WaitUntil = waitUntil });

        // Ek JavaScript bekleme süresi (wkhtmltopdf'in --javascript-delay karşılığı)
        if (options.JavaScriptDelayMs is > 0)
        {
            await page.WaitForTimeoutAsync(options.JavaScriptDelayMs.Value);
        }
    }

    // ── PdfConvertOptions → Playwright PagePdfOptions Dönüşümü ──────

    /// <summary>
    /// Application katmanının PdfConvertOptions modelini Playwright'ın PagePdfOptions'ına dönüştürür.
    /// </summary>
    private static PagePdfOptions BuildPdfOptions(PdfConvertOptions options)
    {
        var pdfOptions = new PagePdfOptions
        {
            Landscape = options.Landscape,
            Scale = options.Scale,
            PrintBackground = options.PrintBackground,
            PreferCSSPageSize = options.PreferCssPageSize,
            DisplayHeaderFooter = options.DisplayHeaderFooter,
            HeaderTemplate = options.HeaderTemplate,
            FooterTemplate = options.FooterTemplate,
            PageRanges = options.PageRanges,
            Margin = new Margin
            {
                Top = options.MarginTop,
                Bottom = options.MarginBottom,
                Left = options.MarginLeft,
                Right = options.MarginRight
            }
        };

        // Özel genişlik/yükseklik belirtildiyse Format yerine kullan
        if (!string.IsNullOrEmpty(options.Width) || !string.IsNullOrEmpty(options.Height))
        {
            pdfOptions.Width = options.Width;
            pdfOptions.Height = options.Height;
        }
        else
        {
            pdfOptions.Format = options.Format;
        }

        return pdfOptions;
    }

    // ── PDF Birleştirme ─────────────────────────────────────────────

    /// <summary>
    /// Birden fazla PDF byte dizisini tek bir PDF belgesinde birleştirir.
    /// </summary>
    private static byte[] MergePdfs(List<byte[]> pdfBytesList)
    {
        using var outputDocument = new PdfDocument();

        foreach (var pdfBytes in pdfBytesList)
        {
            using var stream = new MemoryStream(pdfBytes);
            using var inputDocument = PdfReader.Open(stream, PdfDocumentOpenMode.Import);

            for (var i = 0; i < inputDocument.PageCount; i++)
            {
                outputDocument.AddPage(inputDocument.Pages[i]);
            }
        }

        using var outputStream = new MemoryStream();
        outputDocument.Save(outputStream, false);
        return outputStream.ToArray();
    }

    // ── Akıllı Küçültme (Smart Shrinking) ──────────────────────────

    /// <summary>
    /// wkhtmltopdf'in <c>--enable-smart-shrinking</c> davranışını uygular.
    /// <list type="number">
    ///   <item>Kağıdın yazdırılabilir genişliğini (mm → CSS px) hesaplar</item>
    ///   <item>Viewport'u bu genişliğe ayarlar (doğru ölçüm için)</item>
    ///   <item>İçeriğin gerçek genişliğini <c>scrollWidth</c> ile ölçer</item>
    ///   <item>İçerik taşıyorsa <c>scale</c> değerini otomatik hesaplar</item>
    /// </list>
    /// </summary>
    private async Task ApplySmartShrinkingAsync(IPage page, PdfConvertOptions options, PagePdfOptions pdfOptions)
    {
        var paperWidthMm = GetPaperWidthMm(options);
        var marginLeftMm = ParseCssUnitToMm(options.MarginLeft);
        var marginRightMm = ParseCssUnitToMm(options.MarginRight);
        var printableWidthMm = paperWidthMm - marginLeftMm - marginRightMm;

        // CSS pixel cinsine çevir (1in = 25.4mm, 1in = 96px)
        var printableWidthPx = printableWidthMm / 25.4 * 96.0;

        // Viewport'u yazdırılabilir genişliğe ayarla (içeriğin bu genişlikte nasıl davranacağını ölçmek için)
        await page.SetViewportSizeAsync((int)Math.Ceiling(printableWidthPx), 1080);

        // Layout yeniden hesaplansın
        await page.EvaluateAsync("() => document.body.offsetHeight");

        // İçeriğin gerçek genişliğini ölç
        var contentWidth = await page.EvaluateAsync<double>(
            "() => Math.max(document.body.scrollWidth, document.documentElement.scrollWidth)");

        if (contentWidth > printableWidthPx + 1) // +1 yuvarlama toleransı
        {
            var autoScale = (float)(printableWidthPx / contentWidth);

            // Kullanıcının belirlediği scale ile çarpışmasın; daha küçük olanı al
            autoScale = Math.Min(autoScale, options.Scale);
            autoScale = Math.Clamp(autoScale, 0.1f, 2.0f);

            pdfOptions.Scale = autoScale;

            _logger.LogDebug(
                "Smart shrinking uygulandı: içerik={IcerikPx:F0}px, yazdırılabilir={YazPx:F0}px, ölçek={Olcek:F3}",
                contentWidth, printableWidthPx, autoScale);
        }
        else
        {
            _logger.LogDebug(
                "Smart shrinking: içerik sayfaya sığıyor ({IcerikPx:F0}px ≤ {YazPx:F0}px), ölçekleme gerekmedi",
                contentWidth, printableWidthPx);
        }
    }

    // ── Kağıt Boyutu Tablosu ─────────────────────────────────────────

    /// <summary>
    /// Standart kağıt boyutları (genişlik × yükseklik, mm cinsinden, dikey yönde).
    /// </summary>
    private static readonly Dictionary<string, (double WidthMm, double HeightMm)> PaperSizes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["A0"] = (841, 1189),
            ["A1"] = (594, 841),
            ["A2"] = (420, 594),
            ["A3"] = (297, 420),
            ["A4"] = (210, 297),
            ["A5"] = (148, 210),
            ["A6"] = (105, 148),
            ["Letter"] = (215.9, 279.4),
            ["Legal"] = (215.9, 355.6),
            ["Tabloid"] = (279.4, 431.8),
            ["Ledger"] = (431.8, 279.4),
        };

    /// <summary>
    /// Options'tan kağıdın genişliğini mm olarak hesaplar.
    /// Yatay yönde (Landscape) genişlik ve yükseklik yer değiştirir.
    /// Özel Width belirtilmişse onu kullanır.
    /// </summary>
    private static double GetPaperWidthMm(PdfConvertOptions options)
    {
        if (!string.IsNullOrEmpty(options.Width))
            return ParseCssUnitToMm(options.Width);

        if (PaperSizes.TryGetValue(options.Format, out var size))
            return options.Landscape ? size.HeightMm : size.WidthMm;

        // Bilinmeyen format — A4 varsayılan
        return options.Landscape ? 297 : 210;
    }

    /// <summary>
    /// CSS birimini (mm, cm, in, px) milimetreye çevirir.
    /// Desteklenen formatlar: "10mm", "1cm", "0.5in", "20px", "10" (mm varsayılır).
    /// </summary>
    private static double ParseCssUnitToMm(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return 0;

        value = value.Trim().ToLowerInvariant();

        if (value.EndsWith("mm") && double.TryParse(value[..^2], CultureInfo.InvariantCulture, out var mm))
            return mm;

        if (value.EndsWith("cm") && double.TryParse(value[..^2], CultureInfo.InvariantCulture, out var cm))
            return cm * 10;

        if (value.EndsWith("in") && double.TryParse(value[..^2], CultureInfo.InvariantCulture, out var inch))
            return inch * 25.4;

        if (value.EndsWith("px") && double.TryParse(value[..^2], CultureInfo.InvariantCulture, out var px))
            return px / 96.0 * 25.4;

        // Birimsiz sayı — mm varsay
        if (double.TryParse(value, CultureInfo.InvariantCulture, out var num))
            return num;

        return 0;
    }

    // ── Tarayıcı Yönetimi ───────────────────────────────────────────

    /// <summary>
    /// Chromium tarayıcı örneğini getirir. İlk çağrıda lazy olarak başlatılır.
    /// Bağlantısı kopmuş bir önceki örnek varsa kaynakları serbest bırakılıp yenisi başlatılır.
    /// Double-check locking ile thread-safe'dir.
    /// </summary>
    private async Task<IBrowser> GetBrowserAsync()
    {
        // Alan yerel kopyadan okunur: kilitsiz okumada başka bir istek alanı null yapabilir
        var current = _browser;
        if (current is { IsConnected: true })
            return current;

        await _initLock.WaitAsync();
        try
        {
            current = _browser;
            if (current is { IsConnected: true })
                return current;

            if (current is not null)
                _logger.LogWarning("Chromium tarayıcısının bağlantısı koptu; tarayıcı yeniden başlatılacak");

            await ReleaseBrowserResourcesAsync();

            EnsureBrowserInstalled(_logger);

            _logger.LogInformation("Playwright Chromium tarayıcısı başlatılıyor...");

            _internetGateway ??= InternetGateway.Start(_logger, IsBlockedAddress);
            _playwright = await Playwright.CreateAsync();
            var browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Args = ["--no-sandbox", "--disable-gpu", "--disable-dev-shm-usage", .. _internetGateway.BrowserArgs]
            });

            // Tarayıcı alanı kilitsiz okunur; kimlik ondan önce hazır olmalı
            _userAgent = await ResolveUserAgentAsync(browser).WaitAsync(BrowserOperationTimeout);
            _browser = browser;

            _logger.LogInformation("Playwright Chromium tarayıcısı başarıyla başlatıldı");
            return browser;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// Dış kaynak isteklerinde kullanılacak User-Agent değerini oluşturur.
    /// <para>
    /// Bazı sunucular <c>HeadlessChrome</c> içeren istekleri reddeder ve belgedeki görseller yüklenmez; bu yüzden
    /// <c>Chrome</c> yazılır ve servisin adı eklenir. Sürüm ve işletim sistemi çalışan tarayıcıdan alınır.
    /// </para>
    /// </summary>
    private static async Task<string> ResolveUserAgentAsync(IBrowser browser)
    {
        var session = await browser.NewBrowserCDPSessionAsync();
        var version = await session.SendAsync("Browser.getVersion");
        await session.DetachAsync();

        var userAgent = version!.Value.GetProperty("userAgent").GetString()!;
        return $"{userAgent.Replace("HeadlessChrome/", "Chrome/")} {UserAgentProduct}";
    }

    /// <summary>
    /// Yeni bir tarayıcı bağlamı açar, verilen işi bu bağlamda çalıştırır ve bağlamı kapatır.
    /// <para>
    /// İstek iptal edildiğinde bağlam hemen kapatılır; Chromium işi bırakır ve belleği serbest kalır.
    /// Playwright çağrıları iptal belirteci almaz ve sürücü yanıt vermezse hiç tamamlanmayabilir;
    /// bu yüzden iptalde iş beklenmez ve eşzamanlılık yuvası serbest bırakılır.
    /// </para>
    /// </summary>
    private async Task<T> RunInNewContextAsync<T>(Func<IBrowserContext, Task<T>> work, CancellationToken ct)
    {
        var context = await CreateContextAsync(ct);

        try
        {
            // Bağlamdaki tüm sayfalar için geçerlidir; tekli ve birleştirme dönüşümleri aynı süreyi kullanır
            context.SetDefaultTimeout(PageTimeoutMs);

            using var cancellation = ct.Register(() => _ = CloseContextQuietlyAsync(context));

            var workTask = work(context);

            try
            {
                return await workTask.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (!workTask.IsCompleted)
            {
                // Arka planda biten işin hatası gözlenmemiş görev olarak kalmasın
                _ = workTask.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                throw;
            }
        }
        finally
        {
            await CloseContextQuietlyAsync(context);
        }
    }

    /// <summary>
    /// Dönüşüm için yeni bir tarayıcı bağlamı oluşturur.
    /// <para>
    /// Bağlam oluşturma, tarayıcıya iş verilmeden önceki ilk çağrıdır. Burada alınan hata veya
    /// zaman aşımı, tarayıcının ya da Playwright sürücüsünün bu istekten önce kullanılamaz hale
    /// geldiğini gösterir. Sürücü süreci kapandığında <see cref="IBrowser.IsConnected"/> <c>true</c>
    /// kalmaya devam eder; bu yüzden tarayıcı yeniden başlatılır ve bağlam bir kez daha oluşturulur.
    /// İçerik yüklendikten sonraki hatalarda yeniden deneme yapılmaz: aynı belge tarayıcıyı yeniden çökertebilir.
    /// </para>
    /// </summary>
    private async Task<IBrowserContext> CreateContextAsync(CancellationToken ct)
    {
        var browser = await GetBrowserAsync();

        try
        {
            return await NewContextWithTimeoutAsync(browser, ct);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            _logger.LogWarning(ex,
                "Chromium tarayıcısına veya Playwright sürücüsüne ulaşılamıyor; tarayıcı yeniden başlatılıyor");

            await ResetBrowserAsync(browser);
            browser = await GetBrowserAsync();
            return await NewContextWithTimeoutAsync(browser, ct);
        }
    }

    /// <summary>
    /// <see cref="BrowserOperationTimeout"/> süresi içinde yeni bir bağlam açar.
    /// Süre dolduktan sonra oluşan bağlam açık kalmasın diye kapatılır.
    /// </summary>
    private async Task<IBrowserContext> NewContextWithTimeoutAsync(IBrowser browser, CancellationToken ct)
    {
        var contextTask = browser.NewContextAsync(new BrowserNewContextOptions { UserAgent = _userAgent });

        try
        {
            return await contextTask.WaitAsync(BrowserOperationTimeout, ct);
        }
        catch when (!contextTask.IsCompleted)
        {
            _ = contextTask.ContinueWith(
                t =>
                {
                    if (t.IsCompletedSuccessfully)
                        _ = CloseContextQuietlyAsync(t.Result);
                    else
                        _ = t.Exception; // gözlenmemiş görev hatası kalmasın
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>
    /// Tarayıcı yoklamasının sonucu.
    /// </summary>
    internal enum BrowserProbeResult
    {
        /// <summary>Tarayıcı henüz başlatılmadı.</summary>
        NotStarted,

        /// <summary>Tarayıcı ve Playwright sürücüsü komutlara yanıt veriyor.</summary>
        Responsive,

        /// <summary>Tarayıcının veya Playwright sürücüsünün bağlantısı kopmuş.</summary>
        Unreachable,

        /// <summary>Tarayıcı süresi içinde yanıt vermedi; yoğunluk nedeniyle olabilir.</summary>
        TimedOut
    }

    /// <summary>
    /// Chromium tarayıcısının ve Playwright sürücüsünün komutlara yanıt verip vermediğini
    /// boş bir bağlam açıp kapatarak yoklar. Tarayıcı hiç başlatılmadıysa <c>false</c> döner.
    /// Tarayıcının durumunu değiştirmez.
    /// </summary>
    public async Task<bool> IsBrowserResponsiveAsync(CancellationToken ct = default)
        => await ProbeBrowserAsync(_browser, ct) == BrowserProbeResult.Responsive;

    /// <summary>
    /// Sağlık kontrolü için tarayıcıyı yoklar. Bağlantı kopmuşsa tarayıcının kaynaklarını
    /// serbest bırakır; böylece trafik gelmese de durum kendiliğinden "başlatılmadı"ya döner
    /// ve ilk istekte tarayıcı yeniden başlatılır. Zaman aşımında tarayıcıya dokunulmaz:
    /// yoğunluk altında çalışan dönüşümlerin kesilmemesi gerekir.
    /// </summary>
    internal async Task<BrowserProbeResult> CheckBrowserHealthAsync(CancellationToken ct)
    {
        var browser = _browser;
        var result = await ProbeBrowserAsync(browser, ct);

        if (result == BrowserProbeResult.Unreachable && browser is not null)
        {
            _logger.LogWarning("Sağlık kontrolünde Chromium tarayıcısına veya Playwright sürücüsüne ulaşılamadı; " +
                               "tarayıcı kapatılıyor, ilk istekte yeniden başlatılacak");
            await ResetBrowserAsync(browser);
        }

        return result;
    }

    private async Task<BrowserProbeResult> ProbeBrowserAsync(IBrowser? browser, CancellationToken ct)
    {
        if (browser is null)
            return BrowserProbeResult.NotStarted;

        if (!browser.IsConnected)
            return BrowserProbeResult.Unreachable;

        try
        {
            var context = await NewContextWithTimeoutAsync(browser, ct);
            await CloseContextQuietlyAsync(context);
            return BrowserProbeResult.Responsive;
        }
        catch (PlaywrightException)
        {
            return BrowserProbeResult.Unreachable;
        }
        catch (TimeoutException)
        {
            return BrowserProbeResult.TimedOut;
        }
    }

    /// <summary>
    /// Kullanılamaz hale gelen tarayıcının kaynaklarını serbest bırakır; bir sonraki
    /// <see cref="GetBrowserAsync"/> çağrısı yeni bir tarayıcı başlatır.
    /// Aynı tarayıcı için eş zamanlı gelen çağrılardan yalnızca ilki işlem yapar.
    /// </summary>
    private async Task ResetBrowserAsync(IBrowser failedBrowser)
    {
        await _initLock.WaitAsync();
        try
        {
            if (!ReferenceEquals(_browser, failedBrowser))
                return;

            await ReleaseBrowserResourcesAsync();
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// Mevcut tarayıcıyı kapatır ve Playwright sürücüsünü sonlandırır.
    /// Tarayıcı veya sürücü zaten kapanmışsa oluşan hatalar yutulur.
    /// Çağıran taraf <see cref="_initLock"/> kilidini tutmalıdır.
    /// </summary>
    private async Task ReleaseBrowserResourcesAsync()
    {
        var browser = _browser;
        var playwright = _playwright;
        _browser = null;
        _playwright = null;

        if (browser is not null)
        {
            try
            {
                await browser.CloseAsync().WaitAsync(BrowserOperationTimeout);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Chromium tarayıcısı kapatılamadı; zaten kapanmış olabilir");
            }
        }

        if (playwright is not null)
        {
            try
            {
                // Dispose, sürücü sürecinin kapanmasını eşzamanlı bekler; yanıt vermeyen sürücü kilidi tutmasın
                await Task.Run(playwright.Dispose).WaitAsync(BrowserOperationTimeout);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Playwright sürücüsü kapatılamadı");
            }
        }
    }

    /// <summary>
    /// Tarayıcı bağlamını kapatır. Bağlam, tarayıcı veya sürücü zaten kapanmışsa oluşan hata yutulur;
    /// böylece asıl dönüşüm hatası kapatma hatasıyla örtülmez.
    /// </summary>
    private async Task CloseContextQuietlyAsync(IBrowserContext context)
    {
        try
        {
            await context.CloseAsync().WaitAsync(BrowserOperationTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Tarayıcı bağlamı kapatılamadı; tarayıcı veya sürücü kapanmış olabilir");
        }
    }

    // ── Eşzamanlılık ────────────────────────────────────────────────

    /// <summary>
    /// Bir dönüşüm yuvası boşalana kadar bekler.
    /// Önceden iptal edilmiş istekte <see cref="SemaphoreSlim"/> alt tür olan
    /// <see cref="TaskCanceledException"/> fırlatır; mevcut sözleşmeyi korumak için
    /// bu durumda doğrudan <see cref="OperationCanceledException"/> fırlatılır.
    /// </summary>
    private async Task WaitForConversionSlotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _conversionLimiter.WaitAsync(ct);
    }

    /// <summary>
    /// Eşzamanlı dönüşüm sınırını belirler: önce parametre, sonra
    /// <c>HTMLTOPDF_MAX_CONCURRENCY</c> ortam değişkeni, en son işlemci sayısı.
    /// </summary>
    private int ResolveMaxConcurrency(int? configured)
    {
        if (configured is not null)
        {
            if (configured <= 0)
                throw new ArgumentOutOfRangeException("maxConcurrency", configured, "Eşzamanlı dönüşüm sınırı 0'dan büyük olmalıdır.");

            return configured.Value;
        }

        var raw = Environment.GetEnvironmentVariable(MaxConcurrencyEnvVar);

        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0)
                return value;

            _logger.LogWarning(
                "{Degisken} değeri geçersiz ({Deger}); işlemci sayısı ({Varsayilan}) kullanılacak",
                MaxConcurrencyEnvVar, raw, Environment.ProcessorCount);
        }

        return Environment.ProcessorCount;
    }

    /// <summary>
    /// Sayfa işlemi süresini belirler: önce parametre, sonra
    /// <c>HTMLTOPDF_PAGE_TIMEOUT_MS</c> ortam değişkeni, en son Playwright varsayılanı (30 sn).
    /// </summary>
    private int ResolvePageTimeout(int? configured)
    {
        if (configured is not null)
        {
            if (configured < 0)
                throw new ArgumentOutOfRangeException("pageTimeoutMs", configured, "Sayfa işlemi süresi negatif olamaz.");

            return configured.Value;
        }

        var raw = Environment.GetEnvironmentVariable(PageTimeoutEnvVar);

        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0)
                return value;

            _logger.LogWarning(
                "{Degisken} değeri geçersiz ({Deger}); varsayılan süre ({Varsayilan} ms) kullanılacak",
                PageTimeoutEnvVar, raw, DefaultPageTimeoutMs);
        }

        return DefaultPageTimeoutMs;
    }

    /// <summary>
    /// Tarayıcı ve Playwright kaynaklarını serbest bırakır.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;

        await _initLock.WaitAsync();
        try
        {
            await ReleaseBrowserResourcesAsync();

            if (_internetGateway is not null)
                await _internetGateway.DisposeAsync();
        }
        finally
        {
            _initLock.Release();
        }

        // Semaforlar dispose edilmez: devam eden istekler finally bloğunda Release çağırır.
        // AvailableWaitHandle kullanılmadığı için yönetilmeyen kaynak tutmazlar.
    }
}
