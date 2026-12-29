using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using MERSEL.Services.HtmlToPdf.Infrastructure;
using MERSEL.Services.HtmlToPdf.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MERSEL.Services.HtmlToPdf.Converter.Tests;

/// <summary>
/// Sayfa işlemi süresi (<see cref="PlaywrightPdfConverter.PageTimeoutMs"/>) testleri.
/// HTML'in yüklenmesi, sayfadaki bir kaynağı geç yanıt veren yerel bir HTTP sunucusuyla uzatılır.
/// Testler farklı süre ayarları gerektirdiği için paylaşılan Playwright koleksiyonunu KULLANMAZ.
/// </summary>
public class ConverterPageTimeoutTests
{
    [Fact]
    public void PageTimeoutMs_ShouldDefaultToPlaywrightDefault_WhenNotConfigured()
    {
        // Act
        var converter = new PlaywrightPdfConverter(NullLogger<PlaywrightPdfConverter>.Instance);

        // Assert
        converter.PageTimeoutMs.Should().Be(30_000);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenPageTimeoutIsNegative()
    {
        // Act
        var act = () => new PlaywrightPdfConverter(NullLogger<PlaywrightPdfConverter>.Instance, pageTimeoutMs: -1);

        // Assert
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ConvertAsync_ShouldThrowTimeout_WhenPageLoadExceedsPageTimeout()
    {
        // Arrange — kaynak 10 sn sonra yanıt verir, süre 1 sn.
        // Tarayıcı önceden başlatılır; başlatma süresi ölçüme girmesin.
        await using var server = DelayedHttpServer.Start(TimeSpan.FromSeconds(10));
        await using var converter = new PlaywrightPdfConverter(
            NullLogger<PlaywrightPdfConverter>.Instance, pageTimeoutMs: 1_000) { IsBlockedAddress = _ => false };
        await converter.ConvertAsync(HtmlSamples.ToBytes(HtmlSamples.MinimalHtml));

        // Act
        var sw = Stopwatch.StartNew();
        var act = async () => await converter.ConvertAsync(server.HtmlWithSlowImage);

        // Assert — yükleme, kaynağın yanıt vermesini beklemeden süre dolunca kesilmeli
        await act.Should().ThrowAsync<TimeoutException>();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task ConvertAsync_ShouldSucceed_WhenPageLoadFitsIncreasedPageTimeout()
    {
        // Arrange — kaynak 2 sn sonra yanıt verir, süre 10 sn
        await using var server = DelayedHttpServer.Start(TimeSpan.FromSeconds(2));
        await using var converter = new PlaywrightPdfConverter(
            NullLogger<PlaywrightPdfConverter>.Instance, pageTimeoutMs: 10_000) { IsBlockedAddress = _ => false };

        // Act
        var pdfBytes = await converter.ConvertAsync(server.HtmlWithSlowImage);

        // Assert
        PdfAssert.ShouldBeValidPdf(pdfBytes);
    }

    [Fact]
    public async Task ConvertAndMergeAsync_ShouldThrowTimeout_WhenPageLoadExceedsPageTimeout()
    {
        // Arrange
        await using var server = DelayedHttpServer.Start(TimeSpan.FromSeconds(3));
        await using var converter = new PlaywrightPdfConverter(
            NullLogger<PlaywrightPdfConverter>.Instance, pageTimeoutMs: 1_000) { IsBlockedAddress = _ => false };

        // Act
        var act = async () => await converter.ConvertAndMergeAsync(
            [HtmlSamples.ToBytes(HtmlSamples.MinimalHtml), server.HtmlWithSlowImage]);

        // Assert — süre birleştirme dönüşümündeki sayfalara da uygulanmalı
        await act.Should().ThrowAsync<TimeoutException>();
    }

    /// <summary>
    /// Her isteğe belirtilen süre kadar bekledikten sonra boş bir yanıt dönen yerel HTTP sunucusu.
    /// Sayfadaki bir resim bu sunucudan yüklendiği için "load" olayı en az bu süre kadar gecikir.
    /// </summary>
    private sealed class DelayedHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly TimeSpan _delay;

        private DelayedHttpServer(TimeSpan delay)
        {
            _delay = delay;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _acceptLoop = AcceptLoopAsync();
        }

        public static DelayedHttpServer Start(TimeSpan delay) => new(delay);

        private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public byte[] HtmlWithSlowImage => HtmlSamples.ToBytes(
            $"<html><body><p>Yavaş kaynak</p><img src=\"http://127.0.0.1:{Port}/slow.png\"></body></html>");

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = RespondAsync(client);
                }
            }
            catch (OperationCanceledException)
            {
                // Sunucu kapatıldı
            }
        }

        private async Task RespondAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await Task.Delay(_delay, _cts.Token);
                    var response = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await client.GetStream().WriteAsync(response, _cts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
                {
                    // İstemci bağlantıyı kapattı veya sunucu durduruldu
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            await _acceptLoop;
            _cts.Dispose();
        }
    }
}
