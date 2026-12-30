using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using MERSEL.Services.HtmlToPdf.Infrastructure;
using MERSEL.Services.HtmlToPdf.Tests.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MERSEL.Services.HtmlToPdf.Converter.Tests;

/// <summary>
/// Belgelerin iç ağa ulaşamaması, internete ulaşabilmesi (<see cref="InternetGateway"/>) testleri.
/// Belgeden çıkan istekler, gelen istek yollarını kaydeden yerel bir HTTP sunucusuyla ölçülür; yerel sunucu iç ağ
/// adresidir. İnternetteki sunucuyu temsil etmesi gereken testlerde adres denetimi değiştirilir.
/// Testler farklı ayarlar gerektirdiği için paylaşılan Playwright koleksiyonunu KULLANMAZ.
/// </summary>
public class ConverterNetworkRestrictionTests
{
    /// <summary>Betiğin gönderdiği isteklerin sunucuya ulaşması veya engellenmesi için bekleme (ms).</summary>
    private const int ScriptDelayMs = 1_500;

    private static readonly Application.Models.PdfConvertOptions WithScriptDelay = new() { JavaScriptDelayMs = ScriptDelayMs };

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("2130706433")]
    [InlineData("[::1]")]
    [InlineData("[::ffff:127.0.0.1]")]
    public async Task ConvertAsync_ShouldNotReachInternalHost(string host)
    {
        // Arrange
        await using var server = RecordingHttpServer.Start();
        await using var converter = new PlaywrightPdfConverter(NullLogger<PlaywrightPdfConverter>.Instance);

        // Act
        var pdfBytes = await converter.ConvertAsync(AllRequestTypesHtml(host, server.Port), WithScriptDelay);

        // Assert — belge yine de dönüştürülmeli, hiçbir istek sunucuya ulaşmamalı
        PdfAssert.ShouldBeValidPdf(pdfBytes);
        server.RequestedPaths.Should().BeEmpty();
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    public async Task ConvertAsync_ShouldReachInternetHost(string host)
    {
        // Arrange — yerel sunucu internetteki bir sunucu sayılır
        await using var server = RecordingHttpServer.Start();
        await using var converter = CreateConverter(isBlocked: _ => false);

        // Act
        await converter.ConvertAsync(AllRequestTypesHtml(host, server.Port), WithScriptDelay);

        // Assert
        server.RequestedPaths.Should().Contain(["/img", "/css", "/iframe", "/fetch", "/beacon", "/websocket"]);
    }

    [Fact]
    public async Task ConvertAsync_ShouldNotFollowRedirect_WhenTargetIsInternal()
    {
        // Arrange — internetteki sunucu (127.0.0.1), iç ağdaki bir adrese (127.0.0.2) yönlendirir
        await using var target = RecordingHttpServer.Start();
        await using var server = RecordingHttpServer.Start(redirectTo: $"http://127.0.0.2:{target.Port}/target");
        await using var converter = CreateConverter(isBlocked: IPAddress.Parse("127.0.0.2").Equals);

        // Act
        await converter.ConvertAsync(HtmlSamples.ToBytes(
            $"<html><body><img src=\"http://127.0.0.1:{server.Port}/img\"></body></html>"));

        // Assert
        server.RequestedPaths.Should().Contain("/img");
        target.RequestedPaths.Should().BeEmpty();
    }

    [Fact]
    public async Task ConvertAsync_ShouldNotWaitForPageTimeout_WhenServerResetsConnection()
    {
        // Arrange — sunucu isteği okur, yanıt vermeden bağlantıyı sıfırlar
        await using var server = RecordingHttpServer.Start(resetConnection: true);
        await using var converter = new PlaywrightPdfConverter(
            NullLogger<PlaywrightPdfConverter>.Instance, pageTimeoutMs: 5_000) { IsBlockedAddress = _ => false };

        // Act — bağlantının koptuğu Chromium'a bildirilmezse sayfa süresi dolar ve TimeoutException fırlatılır
        var pdfBytes = await converter.ConvertAsync(HtmlSamples.ToBytes(
            $"<html><body><p>Test</p><img src=\"http://127.0.0.1:{server.Port}/img\"></body></html>"));

        // Assert
        PdfAssert.ShouldBeValidPdf(pdfBytes);
        server.RequestedPaths.Should().Contain("/img");
    }

    [Fact]
    public async Task ConvertAsync_ShouldNotWaitForPageTimeout_WhenServerNeverResponds()
    {
        // Arrange — sunucu isteği okur, bağlantıyı açık tutar ama hiç yanıt vermez
        await using var server = RecordingHttpServer.Start(neverRespond: true);
        await using var converter = new PlaywrightPdfConverter(
            NullLogger<PlaywrightPdfConverter>.Instance, pageTimeoutMs: 20_000) { IsBlockedAddress = _ => false };

        // Act — boşta kalan bağlantı kapatılmazsa sayfa süresi dolar ve TimeoutException fırlatılır
        var pdfBytes = await converter.ConvertAsync(HtmlSamples.ToBytes(
            $"<html><body><p>Test</p><img src=\"http://127.0.0.1:{server.Port}/img\"></body></html>"));

        // Assert
        PdfAssert.ShouldBeValidPdf(pdfBytes);
        server.RequestedPaths.Should().Contain("/img");
    }

    [Fact]
    public async Task ConvertAsync_ShouldNotCutSlowDownload_WhenDataKeepsFlowing()
    {
        // Arrange — sunucu yanıtı, boşta kalma süresinden (10 sn) uzun sürede parça parça gönderir
        await using var server = RecordingHttpServer.Start(slowBody: true);
        await using var converter = CreateConverter(isBlocked: _ => false);

        // Act
        await converter.ConvertAsync(HtmlSamples.ToBytes(
            $"<html><body><p>Test</p><img src=\"http://127.0.0.1:{server.Port}/img\"></body></html>"));

        // Assert — bağlantı yarıda kesilirse sunucu yanıtı tamamlayamaz
        server.CompletedPaths.Should().Contain("/img");
    }

    [Fact]
    public async Task ConvertAsync_ShouldIdentifyServiceInUserAgent_AfterBrowserRestart()
    {
        // Arrange
        await using var server = RecordingHttpServer.Start();
        await using var converter = CreateConverter(isBlocked: _ => false);
        await converter.ConvertAsync(HtmlSamples.ToBytes("<html><body><p>Test</p></body></html>"));
        ConverterResilienceTests.StopPlaywrightDriver(converter);

        // Act
        await converter.ConvertAsync(HtmlSamples.ToBytes(
            $"<html><body><img src=\"http://127.0.0.1:{server.Port}/img\"></body></html>"));

        // Assert
        server.UserAgents.Should().ContainSingle().Which.Should().EndWith(" MerselHtmlToPdf/1.0");
    }

    [Fact]
    public async Task ConvertAsync_ShouldIdentifyServiceInUserAgent()
    {
        // Arrange
        await using var server = RecordingHttpServer.Start();
        await using var converter = CreateConverter(isBlocked: _ => false);

        // Act
        await converter.ConvertAsync(AllRequestTypesHtml("127.0.0.1", server.Port), WithScriptDelay);

        // Assert
        server.UserAgents.Should().NotBeEmpty().And.OnlyContain(userAgent =>
            userAgent.Contains(" Chrome/") && userAgent.EndsWith(" MerselHtmlToPdf/1.0") && !userAgent.Contains("Headless"));
    }

    [Fact]
    public async Task ConvertAsync_ShouldLogBlockedHostNameOnce()
    {
        // Arrange
        await using var server = RecordingHttpServer.Start();
        var logger = new ListLogger();
        await using var converter = new PlaywrightPdfConverter(logger);
        var html = HtmlSamples.ToBytes($"<html><body><img src=\"http://127.0.0.1:{server.Port}/img?vkn=1234567890\"></body></html>");

        // Act
        await converter.ConvertAsync(html);
        await converter.ConvertAsync(html);

        // Assert — yalnızca sunucu adı loglanmalı; yol ve sorgu belgeye ait veri içerebilir
        logger.Messages.Should().ContainSingle(m => m.Contains("engellendi")).Which.Should().Contain("127.0.0.1");
        logger.Messages.Should().NotContain(m => m.Contains("1234567890"));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("100.125.1.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("192.168.1.27", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:172.31.255.254", true)]
    [InlineData("fd00::1", true)]
    [InlineData("fe80::1%4", true)]
    [InlineData("9.255.255.255", false)]
    [InlineData("100.128.0.0", false)]
    [InlineData("172.15.255.255", false)]
    [InlineData("172.32.0.0", false)]
    [InlineData("192.169.0.1", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("2a00:1450:4001:80b::200e", false)]
    public void IsInternal_ShouldRecognizeInternalAddresses(string address, bool expected)
        => InternetGateway.IsInternal(IPAddress.Parse(address)).Should().Be(expected);

    private static PlaywrightPdfConverter CreateConverter(Func<IPAddress, bool> isBlocked)
        => new(NullLogger<PlaywrightPdfConverter>.Instance) { IsBlockedAddress = isBlocked };

    private static byte[] AllRequestTypesHtml(string host, int port)
    {
        var root = $"http://{host}:{port}";
        return HtmlSamples.ToBytes($$"""
            <html><head><link rel="stylesheet" href="{{root}}/css"></head>
            <body><p>Test</p><img src="{{root}}/img"><iframe src="{{root}}/iframe"></iframe>
            <script>
              fetch('{{root}}/fetch', { mode: 'no-cors' }).catch(() => { });
              navigator.sendBeacon('{{root}}/beacon', 'x');
              try { new WebSocket('ws://{{host}}:{{port}}/websocket'); } catch { }
            </script></body></html>
            """);
    }

    /// <summary>
    /// Gelen isteklerin yollarını ve User-Agent değerlerini kaydeden yerel HTTP sunucusu.
    /// Boş yanıt veya yönlendirme döner ya da yanıt vermeden bağlantıyı sıfırlar
    /// veya açık tutar; istenirse yanıtın gövdesini yavaş gönderir.
    /// </summary>
    private sealed class RecordingHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.IPv6Any, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<string> _paths = new();
        private readonly ConcurrentQueue<string> _userAgents = new();
        private readonly bool _resetConnection;
        private readonly bool _neverRespond;
        private readonly bool _slowBody;
        private readonly ConcurrentQueue<string> _completedPaths = new();
        private readonly string _response;
        private readonly Task _acceptLoop;

        private RecordingHttpServer(string? redirectTo, bool resetConnection, bool neverRespond, bool slowBody)
        {
            _resetConnection = resetConnection;
            _neverRespond = neverRespond;
            _slowBody = slowBody;
            var status = redirectTo is null ? "204 No Content" : $"302 Found\r\nLocation: {redirectTo}";
            _response = $"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

            _listener.Server.DualMode = true; // localhost hem ::1 hem 127.0.0.1 olarak çözülebilir
            _listener.Start();
            _acceptLoop = AcceptLoopAsync();
        }

        public static RecordingHttpServer Start(
            string? redirectTo = null, bool resetConnection = false, bool neverRespond = false, bool slowBody = false)
            => new(redirectTo, resetConnection, neverRespond, slowBody);

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public IReadOnlyCollection<string> RequestedPaths => _paths;

        public IReadOnlyCollection<string> UserAgents => _userAgents;

        /// <summary>Yanıtı sonuna kadar gönderilen isteklerin yolları.</summary>
        public IReadOnlyCollection<string> CompletedPaths => _completedPaths;

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                    _ = RespondAsync(await _listener.AcceptTcpClientAsync(_cts.Token));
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
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var requestLine = await reader.ReadLineAsync(_cts.Token);

                    if (requestLine?.Split(' ') is not [_, var path, ..])
                        return;

                    _paths.Enqueue(path);

                    // Başlıkların tamamı okunur; okunmadan kapatılan bağlantı istemcide sıfırlanır
                    while (await reader.ReadLineAsync(_cts.Token) is { Length: > 0 } header)
                    {
                        if (header.StartsWith("User-Agent: ", StringComparison.OrdinalIgnoreCase))
                            _userAgents.Enqueue(header["User-Agent: ".Length..]);
                    }

                    if (_resetConnection)
                    {
                        // Soket doğrudan kapatılır; TcpClient önce normal kapanış (FIN) gönderir
                        client.LingerState = new LingerOption(true, 0);
                        client.Client.Close();
                        return;
                    }

                    if (_neverRespond)
                        await Task.Delay(Timeout.Infinite, _cts.Token);

                    if (_slowBody)
                        await SendSlowBodyAsync(stream);
                    else
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(_response), _cts.Token);

                    _completedPaths.Enqueue(path);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
                {
                    // İstemci bağlantıyı kapattı veya sunucu durduruldu
                }
            }
        }

        /// <summary>Gövdeyi saniyede bir bayt olmak üzere 14 saniyede gönderir.</summary>
        private async Task SendSlowBodyAsync(NetworkStream stream)
        {
            const int length = 14;
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: image/gif\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n"), _cts.Token);

            for (var i = 0; i < length; i++)
            {
                await Task.Delay(1_000, _cts.Token);
                await stream.WriteAsync(new byte[1], _cts.Token);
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

    private sealed class ListLogger : ILogger<PlaywrightPdfConverter>
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _messages.Enqueue(formatter(state, exception));
    }
}
