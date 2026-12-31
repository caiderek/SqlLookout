using System.Net;
using SqlLookout.Storage;

namespace SqlLookout.Tests;

public sealed class HistoryLocationTests
{
    [Fact]
    public async Task The_settings_page_shows_where_the_history_is_kept()
    {
        await using var web = await WebFixture.StartAsync();
        await web.SignInAsAdminAsync();

        var page = WebUtility.HtmlDecode((await web.GetAsync("/settings")).Body);

        Assert.Contains("Where the history is kept", page);
        var at = web.History.Location;
        Assert.Contains($"<td>{at.File ?? at.Database}</td>", page);
        if (!web.IsSqlServer) Assert.Equal(web.DatabaseFile, at.File);
        else Assert.Contains($"<td>{at.Server}</td>", page);
    }

    [Fact]
    public async Task A_sql_server_store_names_its_server_and_database_and_never_the_login()
    {
        await using var store = new SqlServerHistoryStore("Server=DB01\\PROD,1433;Database=SqlLookoutHistory;User Id=watcher;Password=S3cret-Value;TrustServerCertificate=true");

        Assert.Equal(new HistoryLocation("DB01\\PROD,1433", "SqlLookoutHistory", null), store.Location);
        Assert.DoesNotContain("S3cret-Value", store.Location.ToString());
        Assert.DoesNotContain("watcher", store.Location.ToString());
    }

    [Fact]
    public async Task A_file_store_gives_the_full_path_even_when_it_was_named_relatively()
    {
        await using var store = new SqliteHistoryStore("history.db");

        Assert.Equal(Path.GetFullPath("history.db"), store.Location.File);
    }
}
