using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MERSEL.Services.HtmlToPdf.Infrastructure.Diagnostics;

/// <summary>
/// Chromium tarayıcısının bağlı ve çalışır durumda olduğunu doğrulayan sağlık kontrolü.
/// Kubernetes liveness/readiness probe'ları ve yük dengeleyici health check'leri için kullanılır.
/// <para>
/// Tarayıcıya ulaşılamıyorsa durum <c>Unhealthy</c> değil <c>Degraded</c> döner: tarayıcı
/// kendiliğinden yeniden başlatılabildiği için örneğin trafikten çıkarılması veya yeniden
/// başlatılması gerekmez; <c>Unhealthy</c> (HTTP 503) dönülseydi istek gelmeyen örnek
/// trafiğe hiç geri dönemeyebilirdi.
/// </para>
/// </summary>
public sealed class ChromiumHealthCheck : IHealthCheck
{
    private readonly PlaywrightPdfConverter _converter;

    public ChromiumHealthCheck(Application.Interfaces.IHtmlToPdfConverter converter)
    {
        // Singleton olan PlaywrightPdfConverter'ı cast et
        _converter = converter as PlaywrightPdfConverter
                     ?? throw new InvalidOperationException(
                         "ChromiumHealthCheck yalnızca PlaywrightPdfConverter ile kullanılabilir");
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken ct = default)
    {
        return await _converter.CheckBrowserHealthAsync(ct) switch
        {
            PlaywrightPdfConverter.BrowserProbeResult.Responsive =>
                HealthCheckResult.Healthy("Chromium tarayıcısı bağlı ve hazır"),

            PlaywrightPdfConverter.BrowserProbeResult.Unreachable =>
                HealthCheckResult.Degraded(
                    "Chromium tarayıcısına veya Playwright sürücüsüne ulaşılamadı. " +
                    "İlk istek geldiğinde otomatik yeniden başlatılacak."),

            PlaywrightPdfConverter.BrowserProbeResult.TimedOut =>
                HealthCheckResult.Degraded(
                    "Chromium tarayıcısı zamanında yanıt vermedi; yoğunluk nedeniyle olabilir."),

            _ => HealthCheckResult.Degraded(
                "Chromium tarayıcısı henüz başlatılmadı. " +
                "İlk istek geldiğinde otomatik başlatılacak.")
        };
    }
}
