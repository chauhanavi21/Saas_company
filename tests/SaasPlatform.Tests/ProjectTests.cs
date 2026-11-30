using System.Net;
using System.Text.Json;

namespace SaasPlatform.Tests;

public class ProjectTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static async Task<Guid> NewProject(Client c, string name = "Project") =>
        (await (await c.Post("/api/projects", new { name })).Element()).Id();

    private static async Task<JsonElement> NewTask(Client c, Guid pid, object body) =>
        await (await c.Post($"/api/projects/{pid}/tasks", body)).Element();

    [Fact]
    public async Task Create_update_archive_and_delete_a_project()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin, "Alpha");

        var updated = await admin.Put($"/api/projects/{pid}", new { name = "Alpha v2", description = "  notes  " });
        var u = await updated.Element();
        Assert.Equal("Alpha v2", u.GetProperty("name").GetString());
        Assert.Equal("notes", u.GetProperty("description").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Post($"/api/projects/{pid}/archive")).StatusCode);
        Assert.Equal("[]", await (await admin.Get("/api/projects")).Text());
        Assert.Single(await (await admin.Get("/api/projects?includeArchived=true")).List());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Post($"/api/projects/{pid}/unarchive")).StatusCode);
        Assert.Single(await (await admin.Get("/api/projects")).List());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Delete($"/api/projects/{pid}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Get($"/api/projects/{pid}")).StatusCode);
    }

    [Fact]
    public async Task Archived_projects_reject_new_tasks()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        await admin.Post($"/api/projects/{pid}/archive");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Post($"/api/projects/{pid}/tasks", new { title = "late" })).StatusCode);
    }

    [Fact]
    public async Task Project_search_matches_names_and_treats_wildcards_literally()
    {
        var admin = await factory.RegisterCompany();
        await NewProject(admin, "Website Redesign");
        await NewProject(admin, "Mobile App");
        await NewProject(admin, "100% Coverage");

        Assert.Single(await (await admin.Get("/api/projects?search=redesign")).List());
        Assert.Equal("Mobile App", (await (await admin.Get("/api/projects?search=mobile")).List())[0].GetProperty("name").GetString());
        // "%" must not act as a wildcard that matches everything.
        var pct = await (await admin.Get("/api/projects?search=%25")).List();
        Assert.Single(pct);
        Assert.Equal("100% Coverage", pct[0].GetProperty("name").GetString());
        Assert.Empty(await (await admin.Get("/api/projects?search=zzz")).List());
    }

    [Fact]
    public async Task Tasks_default_to_todo_and_medium_and_keep_assignee_priority_and_due_date()
    {
        var admin = await factory.RegisterCompany();
        var member = await factory.AddMember(admin);
        var pid = await NewProject(admin);

        var plain = await NewTask(admin, pid, new { title = "Plain" });
        Assert.Equal("Todo", plain.GetProperty("status").GetString());
        Assert.Equal("Medium", plain.GetProperty("priority").GetString());

        var rich = await NewTask(admin, pid, new { title = "Rich", priority = "high", assigneeUserId = member.Session.UserId, dueDate = "2030-01-15" });
        Assert.Equal("High", rich.GetProperty("priority").GetString());
        Assert.Equal(member.Session.UserId, rich.GetProperty("assigneeUserId").GetGuid());
        Assert.Equal("2030-01-15", rich.GetProperty("dueDate").GetString());
        Assert.False(rich.GetProperty("isOverdue").GetBoolean());
    }

    [Fact]
    public async Task Moving_a_task_updates_status_and_progress_counts()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        var t1 = (await NewTask(admin, pid, new { title = "A" })).Id();
        await NewTask(admin, pid, new { title = "B" });

        var moved = await admin.Send(HttpMethod.Patch, $"/api/projects/{pid}/tasks/{t1}/status", new { status = "done" });
        Assert.Equal("Done", (await moved.Element()).GetProperty("status").GetString());

        var project = await (await admin.Get($"/api/projects/{pid}")).Element();
        Assert.Equal(2, project.GetProperty("taskCount").GetInt32());
        Assert.Equal(1, project.GetProperty("doneCount").GetInt32());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_status_only_move_and_a_title_edit_preserve_both_changes(int order)
    {
        var admin = await factory.RegisterCompany();
        var teammate = await factory.AddMember(admin);
        var pid = await NewProject(admin);
        var task = await NewTask(admin, pid, new { title = "Original", assigneeUserId = teammate.Session.UserId });
        var route = $"/api/projects/{pid}/tasks/{task.Id()}";
        Task<HttpResponseMessage> Move() => teammate.Send(HttpMethod.Patch, route + "/status", new { status = "InProgress" });
        Task<HttpResponseMessage> Rename() => admin.Put(route, new { title = "Renamed", assigneeUserId = teammate.Session.UserId, editVersion = task.Id("editVersion") });
        HttpResponseMessage[] responses = order switch
        {
            0 => [await Rename(), await Move()],
            1 => [await Move(), await Rename()],
            _ => await Task.WhenAll(Rename(), Move())
        };
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        var board = await (await admin.Get($"/api/projects/{pid}/board")).Element();
        var latest = Assert.Single(board.GetProperty("tasks").EnumerateArray());
        Assert.Equal("Renamed", latest.GetProperty("title").GetString());
        Assert.Equal("InProgress", latest.GetProperty("status").GetString());
        Assert.Equal(teammate.Session.UserId, latest.Id("assigneeUserId"));
    }

    [Fact]
    public async Task A_stale_detail_edit_conflicts_and_a_current_edit_can_be_retried()
    {
        var admin = await factory.RegisterCompany();
        var teammate = await factory.AddMember(admin);
        var pid = await NewProject(admin);
        var task = await NewTask(admin, pid, new { title = "Original" });
        var route = $"/api/projects/{pid}/tasks/{task.Id()}";
        var original = task.Id("editVersion");
        var first = await admin.Put(route, new { title = "First edit", editVersion = original });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var current = (await first.Element()).Id("editVersion");
        Assert.NotEqual(original, current);
        Assert.Equal(HttpStatusCode.Conflict, (await teammate.Put(route, new { title = "Stale draft", editVersion = original })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await teammate.Put(route, new { title = "Missing version" })).StatusCode);
        var retry = await teammate.Put(route, new { title = "Reviewed draft", editVersion = current });
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("Reviewed draft", (await retry.Element()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task Task_filters_search_status_assignee_and_mine_work_together()
    {
        var admin = await factory.RegisterCompany();
        var member = await factory.AddMember(admin);
        var pid = await NewProject(admin);
        await NewTask(admin, pid, new { title = "Write docs", assigneeUserId = member.Session.UserId });
        var done = (await NewTask(admin, pid, new { title = "Ship release", assigneeUserId = admin.Session.UserId })).Id();
        await NewTask(admin, pid, new { title = "Fix bug" });
        await admin.Send(HttpMethod.Patch, $"/api/projects/{pid}/tasks/{done}/status", new { status = "Done" });

        Assert.Equal(3, (await (await admin.Get($"/api/projects/{pid}/tasks")).List()).Count);
        Assert.Single(await (await admin.Get($"/api/projects/{pid}/tasks?search=docs")).List());
        Assert.Single(await (await admin.Get($"/api/projects/{pid}/tasks?status=Done")).List());
        Assert.Single(await (await admin.Get($"/api/projects/{pid}/tasks?assignee={member.Session.UserId}")).List());
        Assert.Single(await (await member.Get($"/api/projects/{pid}/tasks?mine=true")).List());
        Assert.Single(await (await admin.Get($"/api/projects/{pid}/tasks?mine=true&status=Done")).List());
        Assert.Empty(await (await admin.Get($"/api/projects/{pid}/tasks?search=docs&status=Done")).List());
    }

    [Fact]
    public async Task Past_due_open_tasks_are_flagged_overdue_but_done_ones_are_not()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        var late = (await NewTask(admin, pid, new { title = "Late", dueDate = "2020-01-01" }));
        Assert.True(late.GetProperty("isOverdue").GetBoolean());

        var done = await admin.Send(HttpMethod.Patch, $"/api/projects/{pid}/tasks/{late.Id()}/status", new { status = "Done" });
        Assert.False((await done.Element()).GetProperty("isOverdue").GetBoolean());
    }

    [Fact]
    public async Task Task_in_the_wrong_project_is_not_found()
    {
        var admin = await factory.RegisterCompany();
        var p1 = await NewProject(admin, "One");
        var p2 = await NewProject(admin, "Two");
        var tid = (await NewTask(admin, p1, new { title = "T" })).Id();

        Assert.Equal(HttpStatusCode.NotFound, (await admin.Send(HttpMethod.Patch, $"/api/projects/{p2}/tasks/{tid}/status", new { status = "Done" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Delete($"/api/projects/{p2}/tasks/{tid}")).StatusCode);
    }

    [Fact]
    public async Task Comments_are_listed_in_order_with_author_and_counted_on_the_task()
    {
        var admin = await factory.RegisterCompany();
        var member = await factory.AddMember(admin);
        var pid = await NewProject(admin);
        var tid = (await NewTask(admin, pid, new { title = "T" })).Id();

        await admin.Post($"/api/projects/{pid}/tasks/{tid}/comments", new { body = "  first  " });
        await member.Post($"/api/projects/{pid}/tasks/{tid}/comments", new { body = "second" });

        var comments = await (await admin.Get($"/api/projects/{pid}/tasks/{tid}/comments")).List();
        Assert.Equal(new[] { "first", "second" }, comments.Select(c => c.GetProperty("body").GetString()).ToArray());
        Assert.Equal(admin.Session.FullName, comments[0].GetProperty("authorName").GetString());

        var task = (await (await admin.Get($"/api/projects/{pid}/tasks")).List())[0];
        Assert.Equal(2, task.GetProperty("commentCount").GetInt32());
    }

    [Fact]
    public async Task Deleting_a_project_removes_its_tasks_and_comments()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        var tid = (await NewTask(admin, pid, new { title = "T" })).Id();
        await admin.Post($"/api/projects/{pid}/tasks/{tid}/comments", new { body = "bye" });

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Delete($"/api/projects/{pid}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Get($"/api/projects/{pid}/tasks/{tid}/comments")).StatusCode);
    }

    [Fact]
    public async Task Dashboard_counts_open_overdue_and_completed_work_and_lists_my_tasks()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        var done = (await NewTask(admin, pid, new { title = "Done one", assigneeUserId = admin.Session.UserId })).Id();
        await NewTask(admin, pid, new { title = "Mine soon", assigneeUserId = admin.Session.UserId, dueDate = "2031-01-01" });
        await NewTask(admin, pid, new { title = "Overdue", dueDate = "2020-01-01" });
        await admin.Send(HttpMethod.Patch, $"/api/projects/{pid}/tasks/{done}/status", new { status = "Done" });

        var d = await (await admin.Get("/api/dashboard")).Element();
        Assert.Equal(1, d.GetProperty("activeProjects").GetInt32());
        Assert.Equal(2, d.GetProperty("openTasks").GetInt32());
        Assert.Equal(1, d.GetProperty("overdueTasks").GetInt32());
        Assert.Equal(1, d.GetProperty("completedThisWeek").GetInt32());

        var mine = d.GetProperty("myTasks").EnumerateArray().ToList();
        Assert.Single(mine); // the done one is excluded
        Assert.Equal("Mine soon", mine[0].GetProperty("title").GetString());
    }

    [Fact]
    public async Task Dashboard_ignores_archived_projects()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        await NewTask(admin, pid, new { title = "T" });
        await admin.Post($"/api/projects/{pid}/archive");

        var d = await (await admin.Get("/api/dashboard")).Element();
        Assert.Equal(0, d.GetProperty("activeProjects").GetInt32());
        Assert.Equal(0, d.GetProperty("openTasks").GetInt32());
    }

    [Fact]
    public async Task Timestamps_are_sent_as_UTC_with_a_Z_so_browsers_do_not_read_them_as_local_time()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        await NewTask(admin, pid, new { title = "T" });

        foreach (var url in new[] { "/api/projects", "/api/activity", "/api/team" })
        {
            var text = await (await admin.Get(url)).Text();
            var stamps = System.Text.RegularExpressions.Regex.Matches(text, "\"(createdAtUtc|atUtc|joinedAtUtc)\":\"([^\"]+)\"");
            Assert.NotEmpty(stamps);
            Assert.All(stamps, m => Assert.EndsWith("Z", m.Groups[2].Value));
        }
    }

    [Fact]
    public async Task Activity_feed_records_who_did_what_newest_first()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin, "Tracked");
        var tid = (await NewTask(admin, pid, new { title = "Step" })).Id();
        await admin.Send(HttpMethod.Patch, $"/api/projects/{pid}/tasks/{tid}/status", new { status = "InProgress" });

        var feed = await (await admin.Get("/api/activity")).List();
        var actions = feed.Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains("company.created", actions);
        Assert.Contains("project.created", actions);
        Assert.Contains("task.created", actions);
        Assert.Contains("task.moved", actions);
        Assert.Equal("task.moved", actions[0]); // newest first
        Assert.All(feed, a => Assert.Equal(admin.Session.FullName, a.GetProperty("actorName").GetString()));

        Assert.Single(await (await admin.Get("/api/activity?take=1")).List());
    }

    private static async Task<string> StoredPriority(Client c, Guid pid, string title)
    {
        var tasks = await (await c.Get($"/api/projects/{pid}/tasks")).List();
        return tasks.Single(t => t.GetProperty("title").GetString() == title).GetProperty("priority").GetString()!;
    }

    // Low is the enum's zero value. EF treats a CLR default on a property with a database default as
    // "not set" and lets the database fill it in, so Low used to be stored as Medium.
    [Theory]
    [InlineData("Low")]
    [InlineData("Medium")]
    [InlineData("High")]
    public async Task A_task_keeps_the_priority_it_is_created_with(string priority)
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        var created = await NewTask(admin, pid, new { title = "t", priority });

        Assert.Equal(priority, created.GetProperty("priority").GetString());
        Assert.Equal(priority, await StoredPriority(admin, pid, "t"));
    }

    [Fact]
    public async Task A_task_without_a_priority_defaults_to_Medium()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        await NewTask(admin, pid, new { title = "plain" });
        Assert.Equal("Medium", await StoredPriority(admin, pid, "plain"));
    }

    [Theory]
    [InlineData("Low")]
    [InlineData("Medium")]
    [InlineData("High")]
    public async Task Updating_a_task_stores_the_new_priority_including_back_to_Low(string priority)
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        var task = await NewTask(admin, pid, new { title = "t", priority = "High" });

        var updated = await (await admin.Put($"/api/projects/{pid}/tasks/{task.Id()}", new { title = "t", priority, editVersion = task.Id("editVersion") })).Element();
        Assert.Equal(priority, updated.GetProperty("priority").GetString());
        Assert.Equal(priority, await StoredPriority(admin, pid, "t"));
    }

    [Fact]
    public async Task An_unknown_priority_is_rejected_and_nothing_is_created()
    {
        var admin = await factory.RegisterCompany();
        var pid = await NewProject(admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Post($"/api/projects/{pid}/tasks", new { title = "x", priority = "Urgent" })).StatusCode);
        Assert.Empty(await (await admin.Get($"/api/projects/{pid}/tasks")).List());
    }
}
