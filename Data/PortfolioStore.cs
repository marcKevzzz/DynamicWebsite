using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Dcd.Web.Models;
using Microsoft.EntityFrameworkCore;

using Row = System.Collections.Generic.Dictionary<string, object>;

namespace Dcd.Web.Data;

public sealed class PortfolioOwnerException : Exception { }

public sealed class ContentImage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [MaxLength(32)] public required string ContentType { get; set; }
    public required byte[] Bytes { get; set; }
}

public sealed class PortfolioStore(AppDbContext db)
{
    private sealed record ContentRow(string Section, string Key, Guid Revision, string Document)
    {
        public T Read<T>() => JsonSerializer.Deserialize<T>(Document)!;
    }

    public async Task SaveAsync(string section, string key, int position, object value, Guid? expectedRevision, bool owner = false)
    {
        var schema = PortfolioSchema.Sections[section];
        // Each portfolio section has its own table but shares this editing flow.
        var records = db.Set<Row>(schema.Table);
        var row = await records.FindAsync(section, key);
        if ((Guid?)row?.GetValueOrDefault("Revision") != expectedRevision)
            throw new DbUpdateConcurrencyException();
        if (row is null)
        {
            if (position < 0)
                position = (await records.MaxAsync(r => (int?)EF.Property<int>(r, "Position")) ?? -1) + 1;
            row = new Row { ["Section"] = section, ["Key"] = key, ["Position"] = position, ["IsOwner"] = owner };
            records.Add(row);
        }

        var document = JsonSerializer.SerializeToElement(value);
        foreach (var name in schema.Fields.Concat(schema.Optional))
            row[name] = document.GetProperty(name).GetString()!;
        if (section == "team" && string.IsNullOrEmpty((string)row["Slot"]))
            row["Slot"] = $"DEV / {(int)row["Position"] + 1:00}";
        row["Revision"] = Guid.NewGuid();
        foreach (var field in schema.Lists)
        {
            var children = db.Set<Row>(field.Table);
            var previous = await children.Where(r => EF.Property<string>(r, "ParentKey") == key)
                .ToDictionaryAsync(r => (int)r["Position"]);
            int index = 0;
            foreach (var item in document.GetProperty(field.Name).EnumerateArray())
            {
                if (previous.Remove(index, out var child)) child[field.Column] = item.GetString()!;
                else children.Add(new Row { ["ParentKey"] = key, ["Position"] = index, [field.Column] = item.GetString()! });
                index++;
            }
            children.RemoveRange(previous.Values);
        }
        await db.SaveChangesAsync();
    }

    public async Task DeleteAsync(string section, string key, Guid expectedRevision)
    {
        var records = db.Set<Row>(PortfolioSchema.Sections[section].Table);
        var row = await records.FindAsync(section, key);
        if (row is null || (Guid)row["Revision"] != expectedRevision) throw new DbUpdateConcurrencyException();
        if ((bool)row["IsOwner"]) throw new PortfolioOwnerException();
        records.Remove(row);
        await db.SaveChangesAsync();
    }

    public async Task OwnerAsync(string key, Guid expectedRevision)
    {
        var team = db.Set<Row>("Team");
        var member = await team.FindAsync("team", key);
        if (member is null || (Guid)member["Revision"] != expectedRevision) throw new DbUpdateConcurrencyException();
        if ((bool)member["IsOwner"]) return;
        var old = await team.SingleOrDefaultAsync(r => EF.Property<bool>(r, "IsOwner"));
        if (old is not null)
        {
            old["IsOwner"] = false;
            old["Revision"] = Guid.NewGuid();
            await db.SaveChangesAsync();
        }
        member["IsOwner"] = true;
        member["Revision"] = Guid.NewGuid();
        await db.SaveChangesAsync();
    }

    public static async Task SeedAsync(AppDbContext db)
    {
        var applied = await db.Database.GetAppliedMigrationsAsync();
        if (!applied.Contains("20261119110000_SignInHistory")) return;
        var previousSignIns = await db.Users.Where(u => u.LastSignInAt != null &&
                !db.SignInHistory.Any(s => s.UserId == u.Id))
            .Select(u => new SignInEntry { UserId = u.Id, OccurredAt = u.LastSignInAt!.Value }).ToListAsync();
        if (previousSignIns.Count > 0)
        {
            db.SignInHistory.AddRange(previousSignIns);
            await db.SaveChangesAsync();
        }
        var store = new PortfolioStore(db);
        if (await db.Set<Row>("Home").AnyAsync())
        {
            const string legacyLink = "https://github.com/marcKevzzz/HelmetCartelOrderingAndManagementSys";
            await db.Set<Row>("Works")
                .Where(row => EF.Property<string>(row, "Key") == "helmet-cartel" &&
                    (EF.Property<string>(row, "Url") == legacyLink || EF.Property<string>(row, "Github") == legacyLink))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => EF.Property<string>(row, "Url"), row =>
                        EF.Property<string>(row, "Url") == legacyLink ? Portfolio.HelmetCartelUrl : EF.Property<string>(row, "Url"))
                    .SetProperty(row => EF.Property<string>(row, "Github"), row =>
                        EF.Property<string>(row, "Github") == legacyLink ? Portfolio.HelmetCartelGithub : EF.Property<string>(row, "Github"))
                    .SetProperty(row => EF.Property<Guid>(row, "Revision"), Guid.NewGuid()));
            return;
        }
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync() : null;
        var seed = Portfolio.Content;
        await store.SaveAsync("home", "settings", 0, seed.Home, null);
        await store.SaveAsync("about", "settings", 0, seed.Company, null);
        await store.SaveAsync("contacts", "settings", 0, seed.Contact, null);
        foreach (var (index, item) in seed.Projects.Index()) await store.SaveAsync("works", item.Id, index, item, null);
        foreach (var (index, item) in seed.Services.Index()) await store.SaveAsync("services", item.Number, index, item, null);
        foreach (var (index, item) in seed.Team.Index())
            await store.SaveAsync("team", item.Id, index, item with { Portrait = $"portrait-{item.Id}.webp", Thumbnail = $"team-{item.Id}.webp" }, null, item.IsOwner);
        if (transaction is not null) await transaction.CommitAsync();
    }

    private async Task<List<ContentRow>> RowsAsync()
    {
        var result = new List<ContentRow>();
        foreach (var (section, schema) in PortfolioSchema.Sections)
        {
            var rows = await db.Set<Row>(schema.Table).AsNoTracking()
                .OrderBy(r => EF.Property<int>(r, "Position")).ThenBy(r => EF.Property<string>(r, "Key")).ToListAsync();
            foreach (var field in schema.Lists)
            {
                var children = await db.Set<Row>(field.Table).AsNoTracking()
                    .OrderBy(r => EF.Property<int>(r, "Position")).ToListAsync();
                var values = children.ToLookup(r => (string)r["ParentKey"], r => (string)r[field.Column]);
                foreach (var row in rows) row[field.Name] = values[(string)row["Key"]].ToArray();
            }
            foreach (var row in rows)
            {
                var key = (string)row["Key"];
                row[section == "services" ? "Number" : "Id"] = key;
                result.Add(new(section, key, (Guid)row["Revision"], JsonSerializer.Serialize(row)));
            }
        }
        return result;
    }

    public async Task<PortfolioPage> ReadAsync()
    {
        var entries = await RowsAsync();
        IEnumerable<ContentRow> Section(string key) => entries.Where(x => x.Section == key);
        return new PortfolioPage(Portfolio.Content.Navigation,
            Section("works").Select(x => x.Read<Project>()).ToArray(),
            Section("services").Select(x => x.Read<Service>()).ToArray(),
            Section("team").Select(x => x.Read<TeamMember>()).ToArray())
        {
            Home = Section("home").Single().Read<HeroContent>(),
            Company = Section("about").Single().Read<CompanyContent>(),
            Contact = Section("contacts").Single().Read<ContactContent>(),
            Revisions = entries.ToDictionary(x => (x.Section, x.Key), x => x.Revision)
        };
    }
}
