# SystemGuardian AI

Десктопное приложение для Windows на **C# / .NET 10 (WPF)**. Следит за нагрузкой и температурами ПК в реальном времени,
автоматически оптимизирует фоновые процессы во время игры или работы, присылает алерты о перегреве в Telegram
и с помощью ИИ объясняет, почему компьютер тормозил.

## Возможности

| | |
|---|---|
| **Мониторинг** | Загрузка и температура CPU/GPU, RAM раз в секунду, живые графики за 60 секунд, топ процессов |
| **Авто-профили** | При запуске игры или программы фоновые процессы из чёрного списка (и, по желанию, все тяжёлые) получают пониженный приоритет; после закрытия всё восстанавливается, итоги сессии сохраняются в SQLite |
| **Telegram-алерты** | Сообщение, если температура CPU/GPU держится выше порога 3 секунды; кулдаун против спама |
| **Telegram-бот** | `/status`, `/top`, `/profiles`, `/sessions`, `/analyze`, `/trim`, `/stress`, вопросы ИИ — отвечает только владельцу |
| **ИИ-диагност** | Разбор игровых сессий, генерация профилей под игру и железо, чат, который сам вызывает функции приложения |
| **Стресс-тест** | Нагружает все ядра CPU и проверяет, что алерт реально доходит до Telegram |

## Запуск

Нужны Windows 10/11 x64 и [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/Dokiton/SystemGuardianAI.git
cd SystemGuardianAI
dotnet build SystemGuardian.sln
```

Приложение запрашивает **права администратора** (`app.manifest` → `requireAdministrator`): без них датчики температуры
не читаются. Запускайте `src\SystemGuardian.Desktop\bin\Debug\net10.0-windows\SystemGuardian.exe` или Visual Studio,
открытую от имени администратора (`dotnet run` из обычной консоли завершится ошибкой 740).

### Один exe без установки .NET

```powershell
dotnet publish src\SystemGuardian.Desktop -p:PublishProfile=SingleExe
```

Результат — `publish\SystemGuardian.exe` (≈92 МБ, .NET встроен).

### Температура CPU

Библиотека LibreHardwareMonitor (0.9.5+) читает датчики процессора через драйвер **PawnIO**. Без него приложение берёт
температуру тепловой зоны ACPI (приблизительно, с пометкой «ACPI»). Для точной температуры ядер:

```powershell
winget install --id namazso.PawnIO --exact
```

## Настройка

Всё настраивается на странице **«Настройки и трей»**:

- **Telegram:** токен бота от [@BotFather](https://t.me/BotFather), Chat ID, пороги температуры и кулдаун.
  Кнопка «Запустить и проверить бота» сохраняет настройки и проверяет токен. Не знаете Chat ID — напишите боту `/start`.
- **ИИ:** провайдер, модель, URL и API-ключ. Кнопки «Загрузить модели» и «Проверить подключение».
- **Трей:** сворачивать ли окно в трей при закрытии.

Данные хранятся в `%LocalAppData%\SystemGuardian`: `guardian.db` (профили и сессии), `settings.json`
(токен бота и API-ключи зашифрованы DPAPI для текущего пользователя Windows), `errors.log`.

### Поддерживаемые ИИ-провайдеры

Ollama (локально, без ключа) · OpenAI · Anthropic Claude · Google Gemini · OpenRouter · Groq · DeepSeek · Mistral ·
Alem AI · любой OpenAI-совместимый сервер (LM Studio, vLLM). Список и настройки по умолчанию —
[`AiProviders.cs`](src/SystemGuardian.Core/Models/AiProviders.cs).

ИИ не работает в фоне: только по кнопке, из чата или (если включено) один раз после окончания сессии.
При запуске игры локальная модель Ollama выгружается из видеопамяти (`keep_alive: 0`).

## Архитектура

```
SystemGuardian.sln
├── src/SystemGuardian.Core      — бизнес-логика, без зависимостей от WPF
│   ├── Models/                  — HardwareMetrics, AppProfile, SessionSummary, AppSettings, ...
│   └── Services/
│       ├── HardwareMonitorService    — датчики (LibreHardwareMonitor, WMI, ACPI)
│       ├── ProcessOptimizerService   — авто-профили, приоритеты, запись сессий
│       ├── AiAnalystService          — IChatClient (Microsoft.Extensions.AI), 3 функции ИИ
│       ├── TelegramAlertService      — алерты о перегреве
│       ├── TelegramBotService        — интерактивный бот
│       ├── StressTestService         — стресс-тест алертов
│       └── Database, SettingsService — SQLite и настройки
└── src/SystemGuardian.Desktop   — WPF (MVVM)
    ├── Views/Pages/             — Дашборд, Авто-профили, ИИ-Диагност, Настройки
    ├── ViewModels/              — CommunityToolkit.Mvvm
    └── App.xaml.cs              — DI-контейнер, запуск сервисов, трей
```

## Безопасность

- Приоритет системных процессов не меняется никогда: `System`, `Idle`, `csrss`, `wininit`, `winlogon`, `services`,
  `lsass`, `smss`, `svchost`, `dwm`, `explorer`, сам SystemGuardian и др. Это касается и профилей, сгенерированных ИИ.
- Процессы служб (сессия 0) затрагиваются, только если явно указаны в чёрном списке.
- Перед восстановлением приоритета проверяются PID и время старта процесса; приоритеты возвращаются и при выходе, и при падении приложения.
- Бот выполняет команды только из чата владельца.
- Стресс-тест останавливается на 95 °C.

## Технологии

.NET 10 · C# · WPF · [WPF-UI](https://github.com/lepoco/wpfui) · CommunityToolkit.Mvvm · LiveChartsCore (SkiaSharp) ·
LibreHardwareMonitorLib · System.Management · Microsoft.Data.Sqlite · Telegram.Bot · Microsoft.Extensions.AI ·
OllamaSharp · OpenAI · Anthropic SDK
