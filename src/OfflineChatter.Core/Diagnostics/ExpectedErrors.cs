using System;
using System.IO;
using System.Net.Http;
using OfflineChatter.Core.Net;

namespace OfflineChatter.Core.Diagnostics;

/// <summary>
/// Ошибки, которые ожидаемы при работе с сервером модели или облачным API: сеть, обрыв и молчание потока,
/// неверный ответ, отмена. Их показывают пользователю текстом; всё остальное — ошибка программы для CrashHandler.
/// Один список вместо копий в каждом catch: при появлении нового вида ошибки (например, тайм-аута простоя стрима)
/// его не забудут в одном из мест.
/// </summary>
public static class ExpectedErrors
{
    public static bool IsRemote(Exception ex) =>
        ex is HttpRequestException or IOException or InvalidOperationException or Newtonsoft.Json.JsonException
            or OperationCanceledException or TimeoutException;

    /// <summary>Короткий текст для строки состояния: тело ответа для HTTP-ошибки, иначе исходное сообщение.</summary>
    public static string Describe(Exception ex) =>
        ex is HttpStatusException hs ? $"HTTP {(int)hs.Status}: {hs.Body}" : ex.GetBaseException().Message;
}
