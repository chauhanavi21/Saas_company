using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using SaasPlatform.Api.Infrastructure;
using SaasPlatform.Application.Common;
using SaasPlatform.Application.Projects;
using SaasPlatform.Domain.Common;

namespace SaasPlatform.Api.Controllers;

/// <summary>Members can create and edit; only admins can delete a project.</summary>
[ApiController]
[Authorize]
[Route("api/projects")]
public class ProjectsController(
    IProjectService projects,
    IHubContext<ProjectBoardHub, IProjectBoardClient> boards,
    ICurrentTenant tenant,
    ILogger<ProjectsController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<ProjectDto>>> List(
        [FromQuery] bool includeArchived, [FromQuery] string? search, CancellationToken ct)
        => Ok(await projects.ListAsync(includeArchived, search, ct));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ProjectDto>> Get(Guid id, CancellationToken ct)
        => Ok(await projects.GetAsync(id, ct));

    [HttpGet("{id:guid}/board")]
    public async Task<ActionResult<ProjectBoardDto>> Board(Guid id, CancellationToken ct)
        => Ok(await projects.GetBoardAsync(id, ct));

    [HttpPost]
    public async Task<ActionResult<ProjectDto>> Create(SaveProjectRequest request, CancellationToken ct)
    {
        var created = await projects.CreateAsync(request, ct);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<ProjectDto>> Update(Guid id, SaveProjectRequest request, CancellationToken ct)
        => await WriteBoardAsync(id, projects.UpdateAsync(id, request, ct));

    [HttpPost("{id:guid}/archive")]
    public async Task<IActionResult> Archive(Guid id, CancellationToken ct)
    {
        await projects.SetArchivedAsync(id, true, ct);
        await NotifyBoardAsync(id);
        return NoContent();
    }

    [HttpPost("{id:guid}/unarchive")]
    public async Task<IActionResult> Unarchive(Guid id, CancellationToken ct)
    {
        await projects.SetArchivedAsync(id, false, ct);
        await NotifyBoardAsync(id);
        return NoContent();
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await projects.DeleteAsync(id, ct);
        await NotifyBoardAsync(id);
        return NoContent();
    }

    [HttpGet("{id:guid}/tasks")]
    public async Task<ActionResult<List<TaskDto>>> ListTasks(
        Guid id, [FromQuery] string? search, [FromQuery] string? status,
        [FromQuery] Guid? assignee, [FromQuery] bool mine, CancellationToken ct)
        => Ok(await projects.ListTasksAsync(id, new TaskQuery(search, status, assignee, mine), ct));

    [HttpPost("{id:guid}/tasks")]
    public async Task<ActionResult<TaskDto>> CreateTask(Guid id, CreateTaskRequest request, CancellationToken ct)
        => await WriteBoardAsync(id, projects.CreateTaskAsync(id, request, ct));

    [HttpPut("{id:guid}/tasks/{taskId:guid}")]
    public async Task<ActionResult<TaskDto>> UpdateTask(Guid id, Guid taskId, UpdateTaskRequest request, CancellationToken ct)
        => await WriteBoardAsync(id, projects.UpdateTaskAsync(id, taskId, request, ct));

    [HttpPatch("{id:guid}/tasks/{taskId:guid}/status")]
    public async Task<ActionResult<TaskDto>> MoveTask(Guid id, Guid taskId, MoveTaskRequest request, CancellationToken ct)
        => await WriteBoardAsync(id, projects.MoveTaskAsync(id, taskId, request, ct));

    [HttpDelete("{id:guid}/tasks/{taskId:guid}")]
    public async Task<IActionResult> DeleteTask(Guid id, Guid taskId, CancellationToken ct)
    {
        await projects.DeleteTaskAsync(id, taskId, ct);
        await NotifyBoardAsync(id);
        return NoContent();
    }

    [HttpGet("{id:guid}/tasks/{taskId:guid}/comments")]
    public async Task<ActionResult<List<CommentDto>>> ListComments(Guid id, Guid taskId, CancellationToken ct)
        => Ok(await projects.ListCommentsAsync(id, taskId, ct));

    [HttpPost("{id:guid}/tasks/{taskId:guid}/comments")]
    public async Task<ActionResult<CommentDto>> AddComment(Guid id, Guid taskId, AddCommentRequest request, CancellationToken ct)
        => await WriteBoardAsync(id, projects.AddCommentAsync(id, taskId, request.Body, ct));

    [HttpDelete("{id:guid}/tasks/{taskId:guid}/comments/{commentId:guid}")]
    public async Task<IActionResult> DeleteComment(Guid id, Guid taskId, Guid commentId, CancellationToken ct)
    {
        await projects.DeleteCommentAsync(id, taskId, commentId, ct);
        await NotifyBoardAsync(id);
        return NoContent();
    }

    private async Task<ActionResult<T>> WriteBoardAsync<T>(Guid id, Task<T> write)
    {
        var saved = await write;
        await NotifyBoardAsync(id);
        return Ok(saved);
    }

    private async Task NotifyBoardAsync(Guid projectId)
    {
        if (tenant.TenantId is not { } tenantId) return;
        try
        {
            await boards.Clients.Group(ProjectBoardHub.Room(tenantId, projectId)).BoardChanged();
        }
        catch (Exception ex)
        {
            // The write has already committed. Reconnecting clients reload the authoritative board.
            logger.LogWarning(ex, "Could not notify clients of a committed project board change.");
        }
    }
}
