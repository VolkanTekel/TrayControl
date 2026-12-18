# TrayControl

Windows 10’da uygulama seslerini, ekran parlaklığını ve Bluetooth bağlantılarını görev çubuğundan yönetin. Saatin yanındaki TrayControl simgesine tıkladığınızda panel **Ses** sekmesinde açılır.

**[Windows x64 için indir](https://github.com/VolkanTekel/TrayControl/releases/latest/download/TrayControl-win-x64.zip)** · [Kurulum](#kurulum) · [Sorun giderme](#sorun-giderme) · [Kaynak koddan derleme](#derleme) · [MIT lisansı](LICENSE)

| Ses | Parlaklık | Bluetooth |
|:---:|:---:|:---:|
| [![Ana çıkış ve uygulama sesleri](docs/Audio.png)](docs/Audio.png) | [![İki monitörün parlaklık ayarları](docs/Brightness.png)](docs/Brightness.png) | [![Eşleşmiş cihazlar ve pil seviyeleri](docs/Bluetooth.png)](docs/Bluetooth.png) |

*Görseller uygulamanın kendi arayüzünden örnek verilerle oluşturuldu. Büyütmek için bir görsele tıklayın.*

## Neler yapabilirsiniz?

- **Ses** · Görüşme sırasında tarayıcının sesini kısın, tek bir uygulamayı sessize alın veya varsayılan ses çıkışını hoparlörden kulaklığa değiştirin.
- **Parlaklık** · Desteklenen ekranların parlaklığını ayrı ayrı ayarlayın. Harici monitörlerde DDC/CI, uygun dahili ekranlarda WMI kullanılır. Donanım kontrolü başarısız olursa uygulama bazı ekranlarda gama ayarıyla görüntüyü karartabilir.
- **Bluetooth** · Bluetooth’u açıp kapatın, eşleşmiş cihazlara bağlanın veya bağlantıyı kesin. Pil bilgisi ileten cihazların şarjını görün. **Yeni Cihaz Ara / Eşleştir** düğmesi Windows’un eşleştirme ayarlarını açar.

## Kurulum

**Hedef sistem** Windows 10 sürüm 2004 (derleme 19041) ve üzeri, x64. Hazır paket .NET çalışma zamanını içerir.

1. Bu deponun **Releases** bölümünden `TrayControl-win-x64.zip` dosyasını indirin ve bir klasöre çıkarın.
2. Hemen denemek için `TrayControl.exe` dosyasını açın. Paneli kapattığınızda uygulama bildirim alanında çalışmaya devam eder.
3. Windows ile otomatik başlatmak için ZIP’i çıkardığınız klasörde PowerShell açıp `.\install.ps1` çalıştırın. Betik uygulamayı `%LOCALAPPDATA%\TrayControl` altına kopyalar, masaüstüne kısayol ekler ve geçerli kullanıcı için otomatik başlatmayı etkinleştirir. İlk açılış için kısayola tıklayın.

> Otomatik başlatma kaydı kurulum klasörünü kullanır. EXE’yi başka bir klasörden çalıştırıyorsanız önce kurulum betiğini kullanın. Otomatik başlatmayı panelin altındaki kutudan kapatabilirsiniz.

**Güncellemek için** simgeye sağ tıklayıp **Çıkış**’ı seçin ve yeni paketteki kurulum betiğini çalıştırın.

**Kaldırmak için** uygulamadan çıkın ve paketteki `.\uninstall.ps1` betiğini çalıştırın. Bu işlem kurulu EXE’yi, masaüstü kısayolunu ve başlangıç kaydını kaldırır. Varsa `crash.log` dosyası korunur. Yalnızca denediyseniz çıkardıktan sonra kullandığınız klasörü silmeniz yeterlidir.

## Sorun giderme

| Belirti | Ne yapabilirsiniz? |
| --- | --- |
| Simge görünmüyor | Saatin yanındaki yukarı oka tıklayıp gizli simgeleri kontrol edin. |
| Bir uygulama ses listesinde yok | Uygulamada ses oynatın, doğru çıkışı seçin ve paneli yenileyin. |
| Monitör tepki vermiyor | Monitör menüsünde DDC/CI’ı etkinleştirin ve **Monitörleri Yenile**’ye tıklayın. Gama ayarı yalnızca görüntüyü karartır. |
| Bluetooth bağlantısı kurulamıyor | Windows ayarlarından eşleşmeyi kontrol edin. Bağlantı ve pil bilgisi desteği cihaza, Bluetooth profiline ve sürücüye bağlıdır. |

Hata bildirirken Windows derlemesini, ilgili sekmeyi ve sorunu tekrarlama adımlarını ekleyin. Günlüklerden ve ekran görüntülerinden kullanıcı adlarını, cihaz adreslerini ve kişisel bilgileri çıkarın.

## Derleme

Windows üzerinde .NET 10 SDK ile proje kökünde çalıştırın.

```powershell
dotnet run --project tests/TrayControl.Tests.csproj -c Release
dotnet run --project TrayControl.csproj -c Release
```

Tek dosyalık x64 sürümünü ve SHA-256 özetini `dist` klasöründe oluşturmak için `.\package.ps1` çalıştırın. Uygulamayı paneli açmadan başlatmak için `TrayControl.exe --minimized` kullanın.
