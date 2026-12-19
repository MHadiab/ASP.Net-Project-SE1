namespace LedgerDashboard.Services;

public static class HoldSearch
{
    public static string ListPath(int limit, string accountId, string transferId, string status)
    {
        var path = $"api/v1/holds?limit={limit}";
        foreach (var (name, value) in new[] { ("account_id", accountId), ("transfer_id", transferId), ("status", status) })
            if (!string.IsNullOrWhiteSpace(value)) path += $"&{name}={Uri.EscapeDataString(value.Trim())}";
        return path;
    }

    public static string NextPage(string path, string cursor) => $"{path}&cursor={Uri.EscapeDataString(cursor)}";
}
