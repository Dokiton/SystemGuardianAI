using System.ClientModel;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace SystemGuardian.Core.Services;

/// <summary>Turns provider / network exceptions into short, actionable Russian messages for the UI.</summary>
public static class AiErrors
{
    /// <summary>Short message for the UI. The full exception is appended to errors.log for diagnosis.</summary>
    public static string Describe(Exception ex)
    {
        Log(ex);
        var status = StatusOf(ex);
        if (status != null)
        {
            return status switch
            {
                401 or 403 => "API-ключ неверный, отозван или не подходит к этому провайдеру (HTTP " + status + ")",
                402 => "На аккаунте провайдера закончились средства (HTTP 402)",
                404 => "Не найдено: проверьте URL API и название модели (HTTP 404)",
                429 => "Превышен лимит запросов или исчерпана квота — подождите или проверьте баланс (HTTP 429)",
                >= 500 when Contains(ex, "Connection error") || Contains(ex, "No fallback model") =>
                    $"Сервер модели у провайдера сейчас недоступен (HTTP {status}). Это сбой на их стороне: попробуйте позже или переключитесь на другого провайдера в настройках",
                >= 500 => $"Ошибка на стороне провайдера, попробуйте позже (HTTP {status})",
                _ => $"HTTP {status}: {Short(ex.Message)}",
            };
        }

        if (Find<SocketException>(ex) != null || Find<HttpRequestException>(ex)?.InnerException is SocketException)
            return "Сервер недоступен — проверьте URL и интернет (для Ollama: запущена ли она)";
        if (ex is TaskCanceledException || Find<TimeoutException>(ex) != null)
            return "Превышено время ожидания ответа";

        return Short(ex.Message);
    }

    private static int? StatusOf(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            switch (e)
            {
                case AiHttpException h: return h.StatusCode;
                case ClientResultException c when c.Status > 0: return c.Status;       // OpenAI SDK
                case HttpRequestException r when r.StatusCode != null: return (int)r.StatusCode;
            }
            // Other SDKs (Anthropic, OllamaSharp) expose a StatusCode property on their own exception types.
            // Telegram.Bot's ApiRequestException calls it ErrorCode.
            var prop = e.GetType().GetProperty("StatusCode") ?? e.GetType().GetProperty("ErrorCode");
            var value = prop?.GetValue(e);
            if (value is HttpStatusCode code) return (int)code;
            if (value is int i && i > 0) return i;
        }
        return null;
    }

    private static bool Contains(Exception ex, string text)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e.Message.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void Log(Exception ex)
    {
        if (ex is OperationCanceledException) return;
        try
        {
            File.AppendAllText(Path.Combine(AppPaths.DataDirectory, "errors.log"), $"[{DateTime.Now:O}] AI: {ex}\n\n");
        }
        catch
        {
            // Logging must never break the UI.
        }
    }

    private static T? Find<T>(Exception ex) where T : Exception
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is T t) return t;
        return null;
    }

    private static string Short(string s) => s.Length > 200 ? s[..200] + "…" : s;
}

/// <summary>Thrown by our own raw HTTP calls (model listing) so the status code survives.</summary>
public sealed class AiHttpException(int statusCode, string body) : Exception($"HTTP {statusCode}: {body}")
{
    public int StatusCode { get; } = statusCode;
}
