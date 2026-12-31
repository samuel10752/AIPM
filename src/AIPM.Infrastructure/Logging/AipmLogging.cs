using Serilog;
using Serilog.Events;

namespace AIPM.Infrastructure.Logging;

/// <summary>
/// Configura o Serilog: arquivo diário em %LocalAppData%\AIPM\logs.
/// Nunca registra chaves de API, prompts ou respostas completas — só metadados
/// (provedor, modelo, status, duração, motivo do fallback).
/// </summary>
public static class AipmLogging
{
    public static LoggerConfiguration Configure(string logDirectory, int retentionDays = 30)
    {
        Directory.CreateDirectory(logDirectory);
        return new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(logDirectory, "aipm-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: retentionDays,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}")
            .Enrich.WithProperty("Application", "AIPM");
    }
}
