using Microsoft.EntityFrameworkCore;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace Dcd.Web.Data;

internal sealed record OrderedField(string Name, string Table, string Column);
internal sealed record PortfolioSection(string Table, string[] Fields, string[] Optional, OrderedField[] Lists);

internal static class PortfolioSchema
{
    internal static readonly Dictionary<string, PortfolioSection> Sections = new()
    {
        ["home"] = new("Home", ["Headline", "SupportingText", "ButtonLabel", "Destination"], [], [new("Images", "HomeImages", "ImagePath")]),
        ["about"] = new("About", ["Name", "Headline", "Description"], ["Logo"], []),
        ["contacts"] = new("Contacts", ["Email", "GitHub", "Facebook", "Instagram"], [], []),
        ["works"] = new("Works", ["Name", "Category", "Url", "TitleSize"], ["Image", "AlternateImage", "Github", "LightImage", "LightAlternateImage"],
            [new("Details", "WorkParagraphs", "Paragraph"), new("Stack", "WorkTechnologies", "Technology")]),
        ["services"] = new("Services", ["Title", "Body", "Cursor"], [], [new("Tags", "ServiceTags", "Tag")]),
        ["team"] = new("Team", ["Slot", "Name", "Role", "Bio", "Status", "SvgShape"], ["Github", "FullName", "Email", "Portrait", "Thumbnail"],
            [new("Stack", "TeamTechnologies", "Technology")])
    };

    internal static void Configure(ModelBuilder builder)
    {
        foreach (var section in Sections.Values)
        {
            var row = builder.SharedTypeEntity<Row>(section.Table);
            row.ToTable(section.Table);
            row.IndexerProperty<string>("Section").HasMaxLength(20);
            row.IndexerProperty<string>("Key").HasMaxLength(80);
            row.HasKey("Section", "Key");
            row.HasAlternateKey("Key");
            row.IndexerProperty<int>("Position");
            row.IndexerProperty<Guid>("Revision").IsConcurrencyToken();
            row.IndexerProperty<bool>("IsOwner");
            row.HasIndex("IsOwner").IsUnique().HasFilter("[IsOwner] = 1");
            foreach (var name in section.Fields) row.IndexerProperty<string>(name).IsRequired();
            foreach (var name in section.Optional) row.IndexerProperty<string>(name);
            foreach (var field in section.Lists)
            {
                var child = builder.SharedTypeEntity<Row>(field.Table);
                child.ToTable(field.Table);
                child.IndexerProperty<string>("ParentKey").HasMaxLength(80);
                child.IndexerProperty<int>("Position");
                child.IndexerProperty<string>(field.Column).IsRequired();
                child.HasKey("ParentKey", "Position");
                child.HasOne(section.Table, null).WithMany().HasForeignKey("ParentKey").HasPrincipalKey("Key")
                    .OnDelete(DeleteBehavior.Cascade);
            }
        }
    }
}
