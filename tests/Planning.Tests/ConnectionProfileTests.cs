using System.Text.Json.Nodes;
using Planning.Desktop;
using Xunit;

namespace Planning.Tests;

public sealed class ConnectionProfileTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".connection.json");
    public void Dispose() => File.Delete(path);

    [Fact]
    public void ProfileKeepsOnlyConnectionInputsAndRequiresFreshConfirmation()
    {
        var settings = new ConnectionSettings(" https://EXAMPLE.invalid:443/team/redmine ", "12、26", "1,2",
            "12=2027-02-05,26=v17", "2027-02-11", "2,3", "6", "14", "18", "7", Confirmed: true);
        settings.SaveProfile(path);
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        string[] fields = ["Version", "Address", "Projects", "Members", "Deadlines", "Holidays",
            "Started", "Cancelled", "Standard", "SkillField", "DailyHours"];
        Assert.Equal(fields.Order(), json.Select(p => p.Key).Order());
        const string normalized = "https://example.invalid/team/redmine/";
        Assert.Equal(normalized, json["Address"]!.GetValue<string>());
        var loaded = ConnectionSettings.LoadProfile(path);
        Assert.Equal(settings with { Address = normalized, Confirmed = false }, loaded);
        var (_, scope, options) = loaded.Parse(RedmineFixture.At);
        Assert.Equal(17, scope.VersionIds![26]);
        Assert.Equal(new DateOnly(2027, 2, 5), options.Deadlines![12]);
        Assert.All(options.Workers, w => Assert.False(w.Complete));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    public void FirstVisitCanUseLoopbackWithoutMembers(string host)
    {
        var root = $"http://{host}:3000/sub/";
        var settings = new ConnectionSettings(root, "12");
        settings.SaveProfile(path);
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["Address"] = root.TrimEnd('/');
        File.WriteAllText(path, json.ToJsonString());
        Assert.Equal(settings, ConnectionSettings.LoadProfile(path));
    }

    [Theory]
    [InlineData("http://example.invalid")]
    [InlineData("http://localhost.example.invalid")]
    [InlineData("file:///redmine")]
    [InlineData("https://user:private-value@example.invalid/")]
    [InlineData("https://example.invalid/redmine/?key=private-value")]
    [InlineData("https://example.invalid/#private-value")]
    public void InvalidAddressCannotOverwriteAProfileOrBeImported(string address)
    {
        var settings = RedmineFixture.Settings;
        settings.SaveProfile(path);
        var original = File.ReadAllText(path);
        var error = Assert.Throws<ArgumentException>(() => (settings with { Address = address }).SaveProfile(path));
        Assert.DoesNotContain("private-value", error.Message);
        Assert.Equal(original, File.ReadAllText(path));
        var json = JsonNode.Parse(original)!;
        json["Address"] = address;
        File.WriteAllText(path, json.ToJsonString());
        var failure = Assert.Throws<InvalidDataException>(() => ConnectionSettings.LoadProfile(path));
        Assert.DoesNotContain("private-value", failure.Message);
    }

    [Theory]
    [InlineData("ApiKey", "\"private-value\"")]
    [InlineData("Confirmed", "true")]
    [InlineData("Version", "2")]
    [InlineData("Members", "null")]
    [InlineData("Projects", "\"\"")]
    [InlineData("Deadlines", "\"99=v7\"")]
    [InlineData("DailyHours", "\"9\"")]
    [InlineData("Holidays", "\"invalid-date\"")]
    [InlineData("Standard", "\"-4\"")]
    public void ImportRejectsUnexpectedOrInvalidFields(string name, string value)
    {
        RedmineFixture.Settings.SaveProfile(path);
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json[name] = JsonNode.Parse(value);
        File.WriteAllText(path, json.ToJsonString());
        Assert.Throws<InvalidDataException>(() => ConnectionSettings.LoadProfile(path));
    }

    [Fact]
    public void MissingAndDuplicateFieldsAreRejected()
    {
        RedmineFixture.Settings.SaveProfile(path);
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        File.WriteAllText(path, json.ToJsonString().Insert(1, "\"Projects\":\"12\","));
        Assert.Throws<InvalidDataException>(() => ConnectionSettings.LoadProfile(path));
        json.Remove("Members");
        File.WriteAllText(path, json.ToJsonString());
        Assert.Throws<InvalidDataException>(() => ConnectionSettings.LoadProfile(path));
    }
}
