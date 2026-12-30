using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace MERSEL.Services.HtmlToPdf.Infrastructure;

/// <summary>
/// Chromium'un bütün bağlantılarının geçtiği yerel SOCKS5 vekili: internete bağlanır, iç ağa bağlanmaz.
/// <para>
/// PDF'e çevrilen belgeyi başka bir firma yazabilir; belge iç ağdaki bir adresi çerçeve veya görsel olarak ekleyip
/// yanıtını PDF'e bastırabilir. Denetim, bağlantı kurulurken adın çözüldüğü IP üzerinde yapılır; bu yüzden IP ile
/// yazılmış adresleri, iç ağa çözülen alan adlarını ve iç ağa yönlendirmeleri de kapsar. İstek yakalama
/// (<c>RouteAsync</c>) yönlendirmeleri ve <c>navigator.sendBeacon</c> isteklerini görmediği için kullanılmaz.
/// </para>
/// <para>
/// Bağlantıyı kesen veya yanıt vermeyen sunucunun bağlantısı kapatılır (<see cref="ConnectTimeout"/>,
/// <see cref="IdleTimeout"/>); Chromium kaynağı yüklenemedi sayar ve belge o kaynak olmadan dönüştürülür.
/// Beklemeler sayfa süresine dahildir.
/// </para>
/// </summary>
internal sealed class InternetGateway : IAsyncDisposable
{
    private const byte SocksVersion = 5;
    private const byte ConnectCommand = 1;
    private const byte Succeeded = 0;
    private const byte NotAllowed = 2;
    private const byte HostUnreachable = 4;
    private const byte CommandNotSupported = 7;

    /// <summary>Adı loglanan en fazla engellenmiş sunucu sayısı; her sunucu bir kez loglanır.</summary>
    private const int MaxLoggedHosts = 200;

    /// <summary>Adı çözme ve bağlanmanın toplam süresi; yanıt vermeyen sunucu sayfa yükleme süresini tüketmesin.</summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// İki yönde de veri akmayan bağlantının açık kalabileceği süre. Yanıt vermeyen sunucu sayfa yükleme süresini
    /// tüketmesin, sessiz bağlantılar birikmesin.
    /// </summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(10);

    /// <summary>İnternette olmayan ağlar: iç ağ, aynı makine, bağlantı yerel (bulut metadata dahil) ve belirsiz adresler.</summary>
    private static readonly IPNetwork[] InternalNetworks =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10")
    ];

    private readonly ILogger _logger;
    private readonly Func<IPAddress, bool> _isBlocked;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<string, byte> _loggedHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Task _acceptLoop;

    private InternetGateway(ILogger logger, Func<IPAddress, bool> isBlocked)
    {
        _logger = logger;
        _isBlocked = isBlocked;
        _listener.Start();
        _acceptLoop = AcceptLoopAsync();
    }

    /// <summary>Vekili boş bir yerel portta başlatır.</summary>
    /// <param name="logger">Engellenen sunucuların yazılacağı log.</param>
    /// <param name="isBlocked">Bağlanılmayacak adresler; uygulamada <see cref="IsInternal"/>.</param>
    public static InternetGateway Start(ILogger logger, Func<IPAddress, bool> isBlocked) => new(logger, isBlocked);

    /// <summary>
    /// Chromium'un bütün trafiğini vekile yönlendiren argümanlar. <c>&lt;-loopback&gt;</c> localhost'u da vekile gönderir;
    /// WebRTC ayarı vekilden geçmeyen UDP trafiğini kapatır.
    /// </summary>
    public IEnumerable<string> BrowserArgs =>
    [
        $"--proxy-server=socks5://{_listener.LocalEndpoint}",
        "--proxy-bypass-list=<-loopback>",
        "--force-webrtc-ip-handling-policy=disable_non_proxied_udp"
    ];

    /// <summary>Adres iç ağda mı (IPv4 karşılığı olan IPv6 adresleri IPv4 olarak denetlenir).</summary>
    public static bool IsInternal(IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return InternalNetworks.Any(network => network.Contains(normalized));
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                _ = ServeAsync(await _listener.AcceptSocketAsync(_stopping.Token));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // İstemci bağlantı kabul edilmeden vazgeçti; dinleme sürer
                _logger.LogDebug(ex, "Chromium bağlantısı kabul edilemedi");
            }
        }
    }

    private async Task ServeAsync(Socket browser)
    {
        try
        {
            await using var browserStream = new NetworkStream(browser, ownsSocket: true);

            if (await ReadRequestAsync(browserStream) is not var (host, port))
                return;

            using var server = await ConnectAsync(browserStream, host, port);
            if (server is null)
                return;

            await using var serverStream = new NetworkStream(server, ownsSocket: false);

            // Bir yön bitince karşı tarafa bildirilir; kalan veri öbür yönde akmaya devam eder.
            // Bir yön hata alırsa öbürü de durdurulur; yoksa Chromium kopan bağlantıyı öğrenemez ve yanıt bekler.
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            connection.CancelAfter(IdleTimeout);
            await Task.WhenAll(
                PumpAsync(browserStream, serverStream, server, IdleTimeout, connection),
                PumpAsync(serverStream, browserStream, browser, Timeout.InfiniteTimeSpan, connection));
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Bağlantı taraflardan birinde kapandı, boşta kalma süresi doldu veya servis duruyor
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Belgenin dış adres bağlantısı işlenemedi");
        }
    }

    /// <summary>SOCKS5 selamlaşmasını yapar ve istenen adresi okur; istek desteklenmiyorsa <c>null</c> döner.</summary>
    private async Task<(string Host, int Port)?> ReadRequestAsync(NetworkStream browser)
    {
        var buffer = new byte[256];

        // Selamlaşma: sürüm, yöntem sayısı, yöntemler → kimlik doğrulama yok (0)
        await ReadAsync(browser, buffer, 2);
        if (buffer[0] != SocksVersion)
            return null;

        await ReadAsync(browser, buffer, buffer[1]);
        await browser.WriteAsync(new byte[] { SocksVersion, 0 }, _stopping.Token);

        // İstek: sürüm, komut, ayrılmış, adres türü
        await ReadAsync(browser, buffer, 4);
        if (buffer[0] != SocksVersion || buffer[1] != ConnectCommand)
        {
            await ReplyAsync(browser, CommandNotSupported);
            return null;
        }

        string host;
        switch (buffer[3])
        {
            case 1:
                await ReadAsync(browser, buffer, 4);
                host = new IPAddress(buffer.AsSpan(0, 4)).ToString();
                break;
            case 3:
                await ReadAsync(browser, buffer, 1);
                int length = buffer[0];
                await ReadAsync(browser, buffer, length);
                host = Encoding.ASCII.GetString(buffer, 0, length);
                break;
            case 4:
                await ReadAsync(browser, buffer, 16);
                host = new IPAddress(buffer.AsSpan(0, 16)).ToString();
                break;
            default:
                return null;
        }

        await ReadAsync(browser, buffer, 2);
        return (host, BinaryPrimitives.ReadUInt16BigEndian(buffer));
    }

    /// <summary>
    /// Adı çözer, IP'yi denetler ve bağlanır. <see cref="ConnectTimeout"/> içinde bağlanamazsa sonucu Chromium'a
    /// bildirir ve <c>null</c> döner.
    /// </summary>
    private async Task<Socket?> ConnectAsync(NetworkStream browser, string host, int port)
    {
        var server = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            // Başlamış DNS sorgusu her platformda iptal edilemez; süre dolunca sonucu beklenmez
            var addresses = await Dns.GetHostAddressesAsync(host, timeout.Token).WaitAsync(timeout.Token);

            if (addresses.Any(_isBlocked))
            {
                LogBlocked(host);
                await ReplyAsync(browser, NotAllowed);
                server.Dispose();
                return null;
            }

            // Ad yeniden çözülmez; denetlenen adreslere bağlanılır
            await server.ConnectAsync(addresses, port, timeout.Token);
            await ReplyAsync(browser, Succeeded);
            return server;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException
            || (ex is OperationCanceledException && !_stopping.IsCancellationRequested))
        {
            server.Dispose();
            await ReplyAsync(browser, HostUnreachable);
            return null;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    /// <summary>Yalnızca sunucu adı loglanır; adresin yolu ve sorgusu belgeye ait veri içerebilir.</summary>
    private void LogBlocked(string host)
    {
        if (_loggedHosts.Count < MaxLoggedHosts && _loggedHosts.TryAdd(host, 0))
            _logger.LogWarning("Belge iç ağdaki bir adrese ulaşmak istedi, engellendi: {Sunucu}", host);
    }

    /// <summary>
    /// Bir yöndeki veriyi karşı tarafa aktarır; kaynak kapanınca bunu karşı tarafa bildirir.
    /// Her veri <see cref="IdleTimeout"/> süresini yeniden başlatır, hata iki yönü de durdurur.
    /// </summary>
    /// <param name="from">Verinin okunduğu taraf.</param>
    /// <param name="to">Verinin yazıldığı taraf.</param>
    /// <param name="toSocket">Yazılan tarafın soketi; kaynak kapanınca gönderme yönü kapatılır.</param>
    /// <param name="writeTimeout">
    /// Yazılan tarafın veriyi alması için beklenecek süre. Chromium için sınırsızdır: uzun süren sayfa betiği okumayı
    /// geciktirebilir, sağlam indirme kesilmemelidir.
    /// </param>
    /// <param name="connection">İki yönün paylaştığı iptal kaynağı.</param>
    private static async Task PumpAsync(
        NetworkStream from, NetworkStream to, Socket toSocket, TimeSpan writeTimeout, CancellationTokenSource connection)
    {
        try
        {
            var buffer = new byte[32 * 1024];
            int count;
            while ((count = await from.ReadAsync(buffer, connection.Token)) > 0)
            {
                connection.CancelAfter(writeTimeout);
                await to.WriteAsync(buffer.AsMemory(0, count), connection.Token);
                connection.CancelAfter(IdleTimeout);
            }

            toSocket.Shutdown(SocketShutdown.Send);
        }
        catch
        {
            await connection.CancelAsync();
            throw;
        }
    }

    private ValueTask ReadAsync(NetworkStream stream, byte[] buffer, int count)
        => stream.ReadExactlyAsync(buffer.AsMemory(0, count), _stopping.Token);

    private ValueTask ReplyAsync(NetworkStream browser, byte result)
        => browser.WriteAsync(new byte[] { SocksVersion, result, 0, 1, 0, 0, 0, 0, 0, 0 }, _stopping.Token);

    /// <summary>Dinlemeyi ve açık bağlantıları kapatır.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        await _acceptLoop;
    }
}
