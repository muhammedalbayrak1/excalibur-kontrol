# Excalibur Kontrol

Casper Excalibur **G770** (anakart `NLAK 001`) için küçük, açık kaynak bir Windows kontrol merkezi. Güç modlarını, klavye ışığını ve sıcaklık/fan göstergelerini tek pencerede toplar.

> **Resmî değildir.** Casper ile bağlantısı yoktur. Uygulama laptopun ürün yazılımına komut gönderir; kullanım sorumluluğu size aittir.

![Sistem sayfası](ekran/sistem.png)

*Ekran görüntüleri örnek verilerle çekilmiştir.*

## Neler yapıyor

- **Güç modları:** Ofis, Oyun, Yüksek Performans. Donanım komutunun yanında Windows güç planındaki işlemci ayarlarını da değiştirir. Ofis'te turbo kapanır, laptop serin ve sessiz çalışır.
- **Göstergeler:** CPU ve GPU'nun hızı, sıcaklığı, yükü ve fan devri; RAM ve disk doluluğu, RAM modül sayısı.
- **Klavye ışığı:** Sol, orta ve sağ bölgeye ayrı renk, 4 donanım efekti, 2 parlaklık.
- **40 egzotik efekt:** Turbo RGB, Kuzey ışıkları, Matrix, Siberpunk, sıcaklığa ve CPU yüküne göre renk ve diğerleri. Karışık çalma var. Tam ekran oyunda hareketli efektler durur.
- **Kısayollar:** Mod, klavye ışığı ve efekt değiştirme; hepsi yeniden atanabilir.
- **Kayıt ve test:** Ölçümleri CSV'ye yazar; modları tam yükte karşılaştırır.

![Egzotik efektler](ekran/egzotik.png)

![Klavye ışığı](ekran/klavye.png)

## Desteklenen donanım

| Model | Anakart | BIOS | Durum |
|---|---|---|---|
| Casper Excalibur G770 (i5-12450H, GTX 1650) | NLAK 001 | CP221 | Denendi |

Yalnızca bu model ve anakartta çalışır; başka bir bilgisayarda donanıma komut göndermez. Şimdiye kadar **tek bir bilgisayarda** denendi.

## Kurulum

Windows 11 ve .NET Framework 4.8 gerekir (Windows 11'de hazır gelir).

1. **Code > Download ZIP** ile indirin ve bir klasöre çıkarın.
2. `kur.cmd` dosyasını çalıştırın, yönetici iznini onaylayın.

Hazır bir `.exe` dağıtılmaz: `kur.cmd`, kaynak kodu Windows'un kendi C# derleyicisiyle sizin bilgisayarınızda derler ve `C:\Program Files\ExcaliburKontrol` klasörüne kurar. İmzasız olduğu için Windows uyarı gösterebilir. Casper'ın Control Center'ını aynı anda çalıştırmayın.

**Kaldırmak için** `kaldir.cmd` dosyasını çalıştırın. Güç planlarının özgün işlemci ayarları geri yüklenir.

## Varsayılan kısayollar

| Kısayol | İşi |
|---|---|
| Ctrl+Shift+F1 / F2 / F3 | Ofis / Oyun / Yüksek Performans |
| Ctrl+Shift+F6 | Sıradaki mod |
| Ctrl+Shift+F4 | Klavye ışığını aç / kapat |
| Ctrl+Shift+F7 | Sıradaki egzotik efekt |

## Bilinen sınırlar

- Klavye donanımda üç bölgelidir; tuş başına renk verilemez.
- Fan hızı elle ayarlanamaz. Tam fan için laptopun kendi **Fn+1** tuşunu kullanın.
- Donanım güç modu komutunun tek başına etkisi doğrulanamadı; ölçülen fark Windows işlemci ayarlarından geliyor olabilir.
- Hareketli efektlerin akıcılığı klavye denetleyicisinin hızına bağlıdır.

## Işığa duyarlılık

Bazı efektler (Polis, Turbo RGB, Yıldırım) yanıp söner. Efektler saniyede en çok 3 yanıp sönmeyle sınırlandı ve bu test ediliyor, ama ışığa duyarlı epilepsisi olanlar için güvenlik garantisi değildir.

## Geliştirme

`ExcaliburKontrol.exe --test` birim testlerini çalıştırır (hata varsa çıkış kodu 1 olur), `--demo` donanıma dokunmadan sahte verilerle açar.

## Teşekkür

Donanım protokolü şu projelerden öğrenildi (ayrıntı: [UCUNCU-TARAF.md](UCUNCU-TARAF.md)):

- [Skavces/linuxcalibur-control-center](https://github.com/Skavces/linuxcalibur-control-center)
- [qazryo/excalibur-control-center-rust](https://github.com/qazryo/excalibur-control-center-rust)
- [czyj1145/Q-Control](https://github.com/czyj1145/Q-Control)

Kodun büyük bölümü Claude (Anthropic) yardımıyla yazıldı.

## Lisans

[MIT](LICENSE)
