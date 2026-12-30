using System.Diagnostics;
using System.Reflection;
using FluentAssertions;
using MERSEL.Services.HtmlToPdf.Application.Models;
using MERSEL.Services.HtmlToPdf.Infrastructure;
using MERSEL.Services.HtmlToPdf.Infrastructure.Diagnostics;
using MERSEL.Services.HtmlToPdf.Tests.Shared;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;
using Xunit;

namespace MERSEL.Services.HtmlToPdf.Converter.Tests;

/// <summary>
/// PlaywrightPdfConverter dayanıklılık testleri.
/// Playwright sürücüsünün kapanmasından sonra toparlanma, eşzamanlılık sınırı ve
/// iptal davranışını kapsar. Testler tarayıcıyı bilerek bozduğu veya sınırladığı için
/// paylaşılan Playwright koleksiyonunu KULLANMAZ; her test kendi converter örneğini oluşturur.
/// </summary>
public class ConverterResilienceTests
{
    private static readonly byte[] MinimalHtmlBytes = HtmlSamples.ToBytes(HtmlSamples.MinimalHtml);

    [Fact]
    public async Task ConvertAsync_ShouldRecover_WhenPlaywrightDriverExits()
    {
        // Arrange — tarayıcıyı başlat, ardından Playwright sürücüsünü kapat
        await using var converter = new PlaywrightPdfConverter(NullLogger<PlaywrightPdfConverter>.Instance);
        await converter.ConvertAsync(MinimalHtmlBytes);

        StopPlaywrightDriver(converter);

        // Sürücü kapandığında tarayıcı nesnesi bağlı görünmeye devam eder; sorun buradan kaynaklanıyordu
        converter.IsBrowserConnected.Should().BeTrue();
        (await converter.IsBrowserResponsiveAsync()).Should().BeFalse();

        // Act
        var pdfBytes = await converter.ConvertAsync(MinimalHtmlBytes);

        // Assert — dönüştürücü tarayıcıyı yeniden başlatıp isteği tamamlamalı
        PdfAssert.ShouldBeValidPdf(pdfBytes);
        (await converter.IsBrowserResponsiveAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task ConvertAndMergeAsync_ShouldRecover_WhenPlaywrightDriverExits()
    {
        // Arrange
        await using var converter = new PlaywrightPdfConverter(NullLogger<PlaywrightPdfConverter>.Instance);
        await converter.ConvertAsync(MinimalHtmlBytes);

        StopPlaywrightDriver(converter);

        // Act
        var pdfBytes = await converter.ConvertAndMergeAsync([MinimalHtmlBytes, MinimalHtmlBytes]);

        // Assert
        PdfAssert.ShouldBeValidPdf(pdfBytes);
        PdfAssert.ShouldHaveAtLeastPages(pdfBytes, 2);
    }

    [Fact]
    public async Task ChromiumHealthCheck_ShouldReturnDegradedAndReleaseBrowser_WhenPlaywrightDriverExits()
    {
        // Arrange
        await using var converter = new PlaywrightPdfConverter(NullLogger<PlaywrightPdfConverter>.Instance);
        var healthCheck = new ChromiumHealthCheck(converter);
        await converter.ConvertAsync(MinimalHtmlBytes);

        var healthyResult = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        StopPlaywrightDriver(converter);

        // Act
        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        // Assert — trafikten çıkarılmaması için 503 (Unhealthy) dönmemeli,
        // kopmuş tarayıcı bırakılmalı ve ilk istekte yeniden başlatılmalı
        healthyResult.Status.Should().Be(HealthStatus.Healthy);
        result.Status.Should().Be(HealthStatus.Degraded);
        converter.IsBrowserStarted.Should().BeFalse();

        PdfAssert.ShouldBeValidPdf(await converter.ConvertAsync(MinimalHtmlBytes));
        (await healthCheck.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task ChromiumHealthCheck_ShouldReturnDegraded_WhenBrowserWasNeverStarted()
    {
        // Arrange
        await using var converter = new PlaywrightPdfConverter(NullLogger<PlaywrightPdfConverter>.Instance);
        var healthCheck = new ChromiumHealthCheck(converter);

        // Act
        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        // Assert
        result.Status.Should().Be(HealthStatus.Degraded);
    }

    [Fact]
    public async Task ConvertAsync_ShouldRunConversionsSequentially_WhenMaxConcurrencyIsOne()
    {
        // Arrange — her dönüşüm en az 500ms sürer
        const int delayMs = 500;
        const int conversionCount = 3;
        await using var converter = new PlaywrightPdfConverter(
            NullLogger<PlaywrightPdfConverter>.Instance, maxConcurrency: 1);
        var options = new PdfConvertOptions { JavaScriptDelayMs = delayMs };
        await converter.ConvertAsync(MinimalHtmlBytes); // tarayıcı başlatma süresi ölçüme girmesin

        // Act
        var sw = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, conversionCount)
            .Select(_ => converter.ConvertAsync(MinimalHtmlBytes, options)));
        sw.Stop();

        // Assert — sınır 1 olduğu için dönüşümler üst üste binmemeli
        converter.MaxConcurrency.Should().Be(1);
        sw.ElapsedMilliseconds.Should().BeGreaterThanOrEqualTo(delayMs * conversionCount);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenMaxConcurrencyIsNotPositive()
    {
        // Act
        var act = () => new PlaywrightPdfConverter(NullLogger<PlaywrightPdfConverter>.Instance, maxConcurrency: 0);

        // Assert
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ConvertAsync_ShouldStopConversion_WhenCancelledDuringConversion()
    {
        // Arrange — tarayıcıyı önceden başlat (başlatma süresi iptal ölçümüne girmesin),
        // ardından 10 saniye bekleyen bir dönüşüm başlat ve 300ms sonra iptal et
        await using var converter = new PlaywrightPdfConverter(NullLogger<PlaywrightPdfConverter>.Instance);
        await converter.ConvertAsync(MinimalHtmlBytes);
        var options = new PdfConvertOptions { JavaScriptDelayMs = 10_000 };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        // Act
        var sw = Stopwatch.StartNew();
        var act = async () => await converter.ConvertAsync(MinimalHtmlBytes, options, cts.Token);

        // Assert — dönüşüm beklemeyi sürdürmeden iptal edilmeli, tarayıcı kullanılabilir kalmalı
        await act.Should().ThrowAsync<OperationCanceledException>();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        var pdfBytes = await converter.ConvertAsync(MinimalHtmlBytes);
        PdfAssert.ShouldBeValidPdf(pdfBytes);
    }

    [Fact]
    public async Task ConvertAsync_ShouldThrowOperationCanceled_WhenCancelledWhileWaitingForSlot()
    {
        // Arrange — tek yuvayı uzun süren bir dönüşüm doldursun
        await using var converter = new PlaywrightPdfConverter(
            NullLogger<PlaywrightPdfConverter>.Instance, maxConcurrency: 1);
        var longRunning = converter.ConvertAsync(MinimalHtmlBytes, new PdfConvertOptions { JavaScriptDelayMs = 2_000 });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        // Act
        var act = async () => await converter.ConvertAsync(MinimalHtmlBytes, new PdfConvertOptions(), cts.Token);

        // Assert — sırada bekleyen istek iptal edilebilmeli, çalışan dönüşüm etkilenmemeli
        await act.Should().ThrowAsync<OperationCanceledException>();
        PdfAssert.ShouldBeValidPdf(await longRunning);
    }

    /// <summary>
    /// Playwright sürücü sürecini kapatır. Canlıda sürücünün beklenmedik şekilde kapanmasıyla
    /// aynı durumu oluşturur: bağlantı kapanır, ancak tarayıcı nesnesi bağlı görünmeye devam eder.
    /// Sürücü süreci Playwright tarafından dışarı açılmadığı için özel alana yansıma ile erişilir.
    /// </summary>
    internal static void StopPlaywrightDriver(PlaywrightPdfConverter converter)
    {
        var field = typeof(PlaywrightPdfConverter).GetField("_playwright", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("_playwright alanı bulunamadı");

        var playwright = (IPlaywright?)field.GetValue(converter)
                         ?? throw new InvalidOperationException("Playwright henüz başlatılmadı");

        playwright.Dispose();
    }
}
