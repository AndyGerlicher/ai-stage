using System.Text.Json;
using Xunit;

namespace WorkItems.Mcp.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public async Task Tools_are_described_scoped_to_the_project_and_use_string_states()
    {
        using var database = new TestDatabase();
        await using var client = await ProtocolClient.ConnectAsync(database);
        var tools = (await client.ListToolsAsync()).GetProperty("tools").EnumerateArray()
            .ToDictionary(tool => tool.GetProperty("name").GetString()!);
        Assert.Equal(["add_note", "ask_human", "create_item", "create_worktree", "delete_item", "get_item",
            "get_project", "list_items", "update_item"], tools.Keys.Order());
        foreach (var tool in tools.Values)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("description").GetString()));
            foreach (var property in tool.GetProperty("inputSchema").GetProperty("properties").EnumerateObject())
            {
                Assert.DoesNotContain(property.Name, new[] { "project", "projectId", "database" });
                Assert.False(string.IsNullOrWhiteSpace(property.Value.GetProperty("description").GetString()));
            }
        }
        Assert.Contains("NeedsHuman", tools["update_item"].GetProperty("inputSchema").GetProperty("properties")
            .GetProperty("state").GetRawText());

        var project = await client.CallAsync("get_project");
        Assert.Equal("Linux migration", project.GetProperty("name").GetString());
        Assert.Equal("Split the port into reviewable PRs", project.GetProperty("goal").GetString());
        Assert.Equal(0, project.GetProperty("counts").GetProperty("Backlog").GetInt32());
        await client.CompleteAsync();
    }

    [Fact]
    public async Task Items_move_freely_but_needs_human_requires_a_question_and_an_answer()
    {
        using var database = new TestDatabase();
        await using var client = await ProtocolClient.ConnectAsync(database);
        var item = await client.CallAsync("create_item", new { title = "Port the scheduler", state = "Ready", owner = "sub-agent A" });
        int number = item.GetProperty("number").GetInt32();
        Assert.Equal(1, number);
        Assert.Equal("Ready", item.GetProperty("state").GetString());
        Assert.Single((await client.CallAsync("list_items", new { state = "Ready" })).EnumerateArray());
        Assert.Empty((await client.CallAsync("list_items", new { state = "Done" })).EnumerateArray());

        item = await client.CallAsync("update_item", new { item = number, state = "Done", result = "Merged", actor = "sub-agent A" });
        item = await client.CallAsync("update_item", new { item = number, state = "Working", note = "Reopened: CI broke" });
        Assert.Equal(("Working", "Merged"), (item.GetProperty("state").GetString(), item.GetProperty("result").GetString()));

        await client.CallAsync("update_item", new { item = number, state = "NeedsHuman" }, "QuestionRequired");
        item = await client.CallAsync("ask_human", new { item = number, question = "Keep the Windows code path?" });
        Assert.Equal("NeedsHuman", item.GetProperty("state").GetString());
        await client.CallAsync("update_item", new { item = number, state = "Ready" }, "AnswerRequired");
        item = await client.CallAsync("update_item", new { item = number, answer = "Yes" });
        Assert.Equal(("Working", "Yes"), (item.GetProperty("state").GetString(), item.GetProperty("answer").GetString()));

        await client.CallAsync("add_note", new { item = number, note = "Split into three PRs", actor = "sub-agent B" });
        var details = await client.CallAsync("get_item", new { item = number });
        var history = details.GetProperty("history").EnumerateArray().ToArray();
        Assert.Equal("sub-agent A", history[1].GetProperty("actor").GetString());
        Assert.Contains("Split into three PRs", history[^1].GetProperty("text").GetString());

        await client.CallAsync("delete_item", new { item = number });
        await client.CallAsync("get_item", new { item = number }, "NotFound");
        await client.CompleteAsync();
    }

    [Fact]
    public async Task Archived_projects_are_readable_but_reject_writes()
    {
        using var database = new TestDatabase();
        database.Store.CreateItem(database.Project.Id, new("Kept"), "user");
        database.Store.SetArchived(database.Project.Id, true);
        await using var client = await ProtocolClient.ConnectAsync(database);
        Assert.True((await client.CallAsync("get_project")).GetProperty("isArchived").GetBoolean());
        Assert.Single((await client.CallAsync("list_items")).EnumerateArray());
        await client.CallAsync("create_item", new { title = "Nope" }, "ArchivedProject");
        await client.CallAsync("create_worktree", new { branch = "nope" }, "ArchivedProject");
        await client.CompleteAsync();
    }

    [Fact]
    public async Task Create_worktree_uses_the_branch_prefix_and_links_the_item()
    {
        using var probe = new TestDatabase();
        string repo = TestDatabase.CreateGitRepository(probe.Root);
        var project = probe.Store.CreateProject("Split", repo, repo);
        probe.Store.CreateItem(project.Id, new("First PR"), "agent");
        await using var client = await ProtocolClient.ConnectAsync(probe, project.Id, branchPrefix: "user/");

        var created = await client.CallAsync("create_worktree", new { branch = "Split 1", startPoint = "HEAD", item = 1 });
        string path = created.GetProperty("path").GetString()!;
        Assert.Equal(Path.Combine(Path.GetDirectoryName(repo)!, "repo.wt", "a1"), path);
        Assert.Equal("user/split-1", created.GetProperty("branch").GetString());
        Assert.Equal("HEAD", created.GetProperty("baseRef").GetString());
        Assert.Equal(TestDatabase.Git(repo, "rev-parse", "HEAD"), created.GetProperty("baseCommit").GetString());
        Assert.Equal("user/split-1", TestDatabase.Git(path, "branch", "--show-current"));
        var linked = probe.Store.GetItem(project.Id, 1);
        Assert.Equal(path, linked.Worktree);
        Assert.Equal(("HEAD", created.GetProperty("baseCommit").GetString()), (linked.BaseRef, linked.BaseCommit));
        await client.CallAsync("create_worktree", new { branch = "split-1", startPoint = "HEAD" }, "InvalidArgument");
        await client.CompleteAsync();
    }

    [Fact]
    public async Task Unknown_project_fails_at_startup()
    {
        using var database = new TestDatabase();
        await using var client = ProtocolClient.Start("--project", Guid.NewGuid().ToString(), "--database", database.Path);
        var errors = await client.CompleteAsync(expectedExitCode: 1);
        Assert.Contains("NotFound", errors);
    }
}
