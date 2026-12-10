<img src="docs/icon.png" width="72" height="72" alt="Иконка WiFiWizard">

# WiFiWizard

Мастер подключения к сети УлГТУ USTU_CORP. Настраивает профиль EAP-TTLS/PAP для текущего пользователя. При отказе показывает, что проверить в первую очередь.

![Главное окно WiFiWizard](docs/screenshot.png)

## Запуск

[Скачайте EXE для Windows 11 x64](https://github.com/eegov/WiFiWizard/releases/download/v0.1.0/WifiWizard-v0.1.0-win-x64-single.exe) и запустите файл. .NET уже входит в сборку.

Если выбрали [ZIP](https://github.com/eegov/WiFiWizard/releases/download/v0.1.0/WifiWizard-v0.1.0-win-x64.zip), распакуйте весь архив и запустите `WifiWizard.exe`.

В кампусе нажмите «Подключиться». Когда Windows запросит данные входа, введите логин и пароль УлГТУ.

Если мастер не может прочитать список сетей, разрешите классическим приложениям доступ к расположению в параметрах Windows.

Сборка рассчитана на **Windows 11 x64**. В кампусе подтверждён вход с профилем USTU_CORP. Windows 10 не проверялась. Windows 7 не поддерживает .NET 10.

Мастер сверяет закреплённый отпечаток сервера. Корень УлГТУ в хранилище Windows не устанавливается. При перевыпуске сертификата выберите «Импорт сертификата».

## Диагностика

На примере ниже сигнал 42%, четыре обрыва за 10 минут. Мастер предлагает сначала проверить радиосвязь.

![Диагностика связи на демонстрационных данных](docs/diagnosis.png)

## Сборка из исходников

Нужны Windows и .NET SDK 10.

```powershell
dotnet build WifiWizard.slnx -c Release
dotnet test WifiWizard.slnx -c Release
.\src\WifiWizard.App\bin\Release\net10.0-windows\WifiWizard.exe
```
