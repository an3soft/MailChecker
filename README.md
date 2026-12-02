# MailChecker

Консольное приложение на .NET 10, которое периодически проверяет почтовый ящик по IMAP
и присылает уведомление в [ntfy](https://ntfy.sh) о письмах, пришедших за текущее число
и ещё не обработанных.

## Что делает приложение

1. По таймеру (интервал задаётся в `appsettings.json`) подключается к IMAP-серверу через
   пакет **MailKit**.
2. Запрашивает у сервера **только письма за текущее число**:
   `UID SEARCH ON <сегодня>` — вся история ящика не перебирается.
3. Получает **краткие сведения**, а не письма целиком:
   `UID FETCH <uid> (UID FLAGS INTERNALDATE ENVELOPE PREVIEW)`. Тело письма и вложения
   не загружаются, `BODY[...]` и `RFC822` в запросе отсутствуют. Если сервер не объявляет
   расширение `PREVIEW`, MailKit добирает превью ограниченным чтением начала текстовой части
   (`BODY.PEEK[...]<0.512>`) — по-прежнему без полного письма и вложений.
4. Сравнивает полученные UID с сохранённым состоянием и отправляет **NtfyClient**-уведомление
   для каждого нового письма.
5. Сохраняет обработанные UID в файл состояния, поэтому повторных уведомлений об одном
   и том же письме не будет. При смене суток или `UIDVALIDITY` набор обработанных писем
   сбрасывается.

Тело уведомления — Markdown (`X-Markdown`/`markdown: true`) с полями:

```
**От:** Иван Петров <ivan@example.com>
**Получено:** 02.12.2026 15:30
**Тема:** Счёт за ноябрь
**Краткое содержание:** Направляю счёт за прошлый месяц, прошу оплатить до 10 числа.
```

## Качество кода

В проекте приложения подключены анализаторы Roslynator, SonarAnalyzer и StyleCop,
настройки — в `.editorconfig`. StyleCop оставлен только с правилом SA1600, поэтому
все `public`/`internal` элементы должны иметь XML-документацию; для этого включена
генерация XML-файла документации. Сборка должна проходить без предупреждений.

## Структура

```
MailChecker.slnx
src/MailChecker/
  Program.cs                                Host Builder, конфигурация, DI
  Composition/MailCheckerServiceCollectionExtensions.cs  регистрация служб
  Configuration/MailCheckerOptions.cs       секция MailChecker
  Configuration/ImapOptions.cs              секция MailChecker:Imap
  Configuration/NtfyNotificationOptions.cs  секция Ntfy (тема, заголовок, приоритет, теги)
  Services/MailCheckerService.cs            BackgroundService: опрос IMAP и отправка
  Services/SeenStateStore.cs                файл состояния обработанных UID
  Services/MessageFormatter.cs              Markdown-тело и форматирование отправителя
  appsettings.json                          настройки
tests/MailChecker.Tests/                    xUnit-тесты, включая сквозные
```

## Настройка

Все параметры находятся в `appsettings.json` (копируется в каталог сборки) и могут быть
переопределены переменными окружения с префиксами `MailChecker__` и `Ntfy__`.

```json
{
  "MailChecker": {
    "PollInterval": "00:01:00",
    "StateFilePath": "mailchecker-state.json",
    "Imap": {
      "Host": "imap.example.com",
      "Port": 993,
      "UseSsl": true,
      "Username": "user@example.com",
      "Password": "change-me",
      "Folder": "INBOX",
      "TimeZoneId": null
    }
  },
  "Ntfy": {
    "BaseUrl": "https://ntfy.sh",
    "Token": "",
    "Timeout": "00:00:30",
    "Topic": "mailchecker",
    "Title": "Новые письма",
    "Priority": "Default",
    "Tags": [ "email", "mail" ]
  }
}
```

| Ключ | Назначение |
| --- | --- |
| `MailChecker:PollInterval` | Периодичность проверки (`TimeSpan`), по умолчанию `00:01:00`. |
| `MailChecker:StateFilePath` | Путь к файлу состояния; по умолчанию рядом с исполняемым файлом. |
| `MailChecker:Imap:Host` | Адрес IMAP-сервера. |
| `MailChecker:Imap:Port` | Порт; 993 для IMAPS, 143 для открытого IMAP. |
| `MailChecker:Imap:UseSsl` | `true` — TLS при подключении, `false` — без шифрования. |
| `MailChecker:Imap:Username`, `Password` | Учётные данные. |
| `MailChecker:Imap:Folder` | Почтовый ящик, по умолчанию `INBOX`. |
| `MailChecker:Imap:TimeZoneId` | Пояс, в котором определяется «текущее число» (например, `Europe/Moscow`). |
| `Ntfy:BaseUrl` | Адрес сервера ntfy. |
| `Ntfy:Token` | Bearer-токен доступа (пустая строка — анонимная публикация). |
| `Ntfy:Topic` | Тема подписки. |
| `Ntfy:Title` | Заголовок уведомления. |
| `Ntfy:Priority` | Приоритет: `Min`, `Low`, `Default`, `High`, `Max`/`Urgent`. |
| `Ntfy:Tags` | Массив тегов уведомления. |

Параметры читаются в контейнере через `IOptions<T>`; некорректные значения (например,
`PollInterval = 00:00:00`) выявляются при старте, и приложение завершается с кодом 1 и
понятным сообщением.

## Запуск

```bash
dotnet run --project src/MailChecker -c Release
```

Проверка выполняется сразу при старте, затем — с заданным интервалом. Остановка — `Ctrl+C`.

## Тесты

```bash
dotnet test MailChecker.slnx -c Release
```

Тесты поднимают собственные фейковые IMAP- и ntfy-серверы (реализованы на C# внутри
тестового проекта) и прогоняют настоящую `MailCheckerService` с настоящим `NtfyClient`,
поэтому проверяются реальные IMAP-команды и реальное HTTP-тело публикации.

This project includes code that was generated with the assistance of AI tools (DeepSeek).