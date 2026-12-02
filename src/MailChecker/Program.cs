using MailChecker.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

// Host Builder с DI: конфигурация читается из appsettings.json рядом с исполняемым файлом.
var settingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
if (!File.Exists(settingsPath))
{
    await Console.Error.WriteLineAsync(
        $"Файл настроек не найден: {settingsPath}{Environment.NewLine}" +
        "Скопируйте appsettings.json в каталог приложения и заполните параметры IMAP и ntfy.");
    return 1;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

builder.Configuration
    .AddJsonFile(settingsPath, optional: false, reloadOnChange: true)
    .AddEnvironmentVariables();

builder.Services.AddMailChecker(builder.Configuration);

using var host = builder.Build();

try
{
    await host.RunAsync();
    return 0;
}
catch (OptionsValidationException exception)
{
    await Console.Error.WriteLineAsync("Некорректные настройки в appsettings.json:");
    foreach (var failure in exception.Failures)
    {
        await Console.Error.WriteLineAsync($"  - {failure}");
    }

    return 1;
}
