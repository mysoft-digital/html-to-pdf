# Changelog

Bu proje [Semantic Versioning](https://semver.org/lang/tr/) kullanır.

## [Unreleased]

### Eklenenler

- **Eşzamanlılık sınırı**: Aynı anda çalışan dönüşüm sayısı `HTMLTOPDF_MAX_CONCURRENCY` ortam değişkeniyle sınırlanır (varsayılan: işlemci sayısı); fazlası sırada bekler
- **Sayfa işlemi süresi**: HTML yükleme gibi sayfa işlemlerinin süresi `HTMLTOPDF_PAGE_TIMEOUT_MS` ortam değişkeniyle ayarlanabilir (varsayılan: 30 sn, Playwright varsayılanı)
- **İç ağ engeli**: Belgeler internetteki kaynakları yükleyebilir, iç ağdaki ve servisin kendi makinesindeki adreslere bağlanamaz (IP ile yazılan adres, iç ağa çözülen alan adı ve yönlendirme dahil). Belge o kaynak olmadan dönüştürülür, sunucu adı uyarı olarak loglanır

### Düzeltmeler

- Belgedeki bir dış kaynağın sunucusu bağlantıyı kestiğinde dönüşüm sayfa süresi dolana kadar bekleyip başarısız oluyordu; belge artık o kaynak olmadan dönüştürülür
- User-Agent değerinde `HeadlessChrome` geçen istekleri reddeden sunuculardaki görseller PDF'te görünmüyordu; bu değer artık `HeadlessChrome` içermez ve servisin adını (`MerselHtmlToPdf/1.0`) taşır
- Yanıt vermeyen dış sunucu, sayfa süresi dolana kadar beklenip dönüşümü başarısız kılıyordu; 5 saniyede bağlanılamayan veya 10 saniye veri akmayan bağlantı kapatılır, belge o kaynak olmadan dönüştürülür
- Playwright sürücü süreci kapandığında tarayıcı bağlı görünmeye devam ettiği için servis yeniden başlatılana kadar tüm dönüşümlerin başarısız olması giderildi; tarayıcı bir sonraki istekte yeniden başlatılır
- Çöken tarayıcı yeniden başlatılırken önceki Playwright sürücüsü kapatılmıyordu
- İstek iptal edildiğinde (istemci bağlantıyı kapattığında) dönüşüm durdurulur ve tarayıcı belleği serbest bırakılır
- Tarayıcı bağlamı kapatılırken oluşan hata asıl dönüşüm hatasını örtmüyor
- Sağlık kontrolü, Playwright sürücüsü kapanmışken `Healthy` dönmüyor; bağlantısı kopan tarayıcıyı kapatır, ilk istekte yeniden başlatılır

### Davranış Değişiklikleri

- Dış kaynak isteklerinin User-Agent değeri `HeadlessChrome/<sürüm>` yerine `Chrome/<sürüm> ... MerselHtmlToPdf/1.0` oldu
- İlk yanıtı 10 saniyeden uzun süren dış kaynaklar artık PDF'e girmez (önceden sayfa süresi dolana kadar beklenirdi)
- Eşzamanlı dönüşüm sayısı varsayılan olarak işlemci sayısıyla sınırlıdır (önceden sınırsızdı); yoğun anlarda istekler sırada bekleyebilir
- Önceden iptal edilmiş `CancellationToken` ile çağrılan `ConvertAsync` artık dönüşüme başlamadan `OperationCanceledException` fırlatır
- Sağlık kontrolü tarayıcıyı boş bir bağlam açıp kapatarak yoklar; tarayıcı sorunlarında `Degraded` döner

## [1.1.0] - 2026-02-09

### Eklenenler

- **OpenTelemetry Metrikleri**: Dönüşüm sayısı, süre, boyut ve hata oranı metrikleri (`System.Diagnostics.Metrics`)
- **Prometheus Endpoint**: `/metrics` endpoint'i ile Prometheus-uyumlu metrik dışa aktarımı
- **Dağıtık İzleme (Tracing)**: Her dönüşüm işlemi için ActivitySource span'ları
- **Chromium Sağlık Kontrolü**: ASP.NET Core HealthCheck altyapısı ile Chromium bağlantı durumu
- **GitHub Actions CI/CD**: Otomatik build, test, NuGet yayınlama ve Docker image push
- **NuGet Paket Altyapısı**: `MERSEL.Services.HtmlToPdf.Client` ve `Application` paketleri
- **GitHub Release Otomasyonu**: Tag push ile otomatik release notes ve paket eki

### İyileştirmeler

- Sağlık kontrolü artık Chromium tarayıcısının bağlantı durumunu da raporlar
- ASP.NET Core HTTP istek ve .NET Runtime metrikleri otomatik toplanır
- `AddHtmlToPdfInfrastructure()` artık `IMeterFactory` kaydını otomatik yapar

## [1.0.0] - 2025-02-08

### Eklenenler

- **Tek HTML → PDF dönüşümü**: `POST /convert` endpoint'i
- **Çoklu HTML → Birleştirilmiş PDF**: `POST /convert/merge` endpoint'i
- **Playwright (Chromium) tabanlı render**: Tam CSS/JS desteği ile piksel mükemmelliğinde PDF çıktısı
- **PdfSharpCore ile PDF birleştirme**: Birden fazla HTML'i tek PDF'te birleştirme
- **İstemci SDK'sı**: .NET tüketicileri için `HtmlToPdfClient` HTTP istemcisi
- **DI uzantı metodları**: `AddHtmlToPdfInfrastructure()` ve `AddHtmlToPdfClient()`
- **Otomatik Chromium yükleme**: Uygulama başlangıcında tarayıcı kontrolü ve indirme
- **Docker desteği**: Üretim hazır Dockerfile
- **Serilog entegrasyonu**: Yapılandırılmış loglama (Console + Seq)
- **OpenAPI/Scalar desteği**: Etkileşimli API dokümantasyonu
- **Sağlık kontrolü**: `GET /health` endpoint'i
- **Kapsamlı test paketi**: 50+ birim ve entegrasyon testi
