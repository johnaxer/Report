namespace Report.Web.Services;

public sealed class RoleChangeNotifier(ILogger<RoleChangeNotifier> logger)
{
    public event Action<string>? Changed;

    public void Notify(string userId)
    {
        var handlers = Changed?.GetInvocationList();
        if (handlers is null) return;

        foreach (var handler in handlers.Cast<Action<string>>())
        {
            try { handler(userId); }
            catch (Exception ex) { logger.LogWarning(ex, "Role change subscriber failed for {UserId}.", userId); }
        }
    }
}
