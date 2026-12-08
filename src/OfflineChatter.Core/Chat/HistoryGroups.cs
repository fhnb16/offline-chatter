using System;

namespace OfflineChatter.Core.Chat;

/// <summary>Группа чата в боковой панели. Порядок значений — порядок групп в списке.</summary>
public enum HistoryGroup
{
    Pinned,
    Today,
    Yesterday,
    Week,
    Month,
    Earlier,
}

/// <summary>Группировка истории по дате последнего изменения, по местному календарю пользователя.</summary>
public static class HistoryGroups
{
    /// <param name="pinned">Закреплённые всегда наверху, независимо от даты.</param>
    /// <param name="updatedUtc">Время последнего изменения чата (UTC).</param>
    /// <param name="nowLocal">Текущее местное время (параметр — ради тестов).</param>
    public static HistoryGroup For(bool pinned, DateTime updatedUtc, DateTime nowLocal)
    {
        if (pinned) return HistoryGroup.Pinned;
        var day = (updatedUtc.Kind == DateTimeKind.Local ? updatedUtc : DateTime.SpecifyKind(updatedUtc, DateTimeKind.Utc).ToLocalTime()).Date;
        var today = nowLocal.Date;
        // Будущая дата (часы переводили назад) считается сегодняшней
        if (day >= today) return HistoryGroup.Today;
        if (day == today.AddDays(-1)) return HistoryGroup.Yesterday;
        if (day > today.AddDays(-7)) return HistoryGroup.Week;
        if (day > today.AddDays(-30)) return HistoryGroup.Month;
        return HistoryGroup.Earlier;
    }
}
