namespace Casazen.Core.Users.Services;

public static class TodayOrder
{
    public const string InvalidCode = "today_order_invalid";

    // Arrivals and duties of law always come first: a person only orders the groups after them.
    public static readonly IReadOnlyList<string> Groups = ["answers", "homes", "money", "rest"];

    public static bool IsValid(IReadOnlyList<string>? order) =>
        order is not null && order.Count == Groups.Count && order.Distinct(StringComparer.Ordinal).Count() == Groups.Count && order.All(Groups.Contains);

    public static string Format(IReadOnlyList<string> order) => string.Join(',', order);

    public static IReadOnlyList<string>? Parse(string? stored)
    {
        var order = stored?.Split(',');
        return IsValid(order) ? order : null;
    }
}
