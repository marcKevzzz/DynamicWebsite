namespace Dcd.Web.Data;

internal static class ActivityLog
{
    public static void Add(AppDbContext db, string action, string subject, string icon, string actor)
    {
        db.Activities.Add(new ActivityEntry { Action = action, Subject = subject, Icon = icon, Actor = actor });
    }
}
