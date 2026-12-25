using System.Text.Json;
using System.Text.Json.Serialization;
using Lokn.Core;

namespace Lokn.Modules.Conversations;

/// <summary>Describes a task: a chat with the agent and its own layout, or, without a chat, only a layout of other panels such as notes or the feed.</summary>
/// <param name="Draft">The prompt text typed but not yet accepted by the backend, or null when the composer is empty.</param>
/// <param name="IsPinned">Whether the task stays at the top of its project or the chats outside projects.</param>
/// <param name="IsTitleChosen">Whether the user named the task, so no generated title replaces it.</param>
/// <param name="IsTitleGenerated">Whether the title was already summarized by a model, so it is not summarized again.</param>
/// <param name="CreatedAt">When the task was started, which fixes its place in the sidebar until the user moves a task among it and its neighbors.</param>
/// <param name="HasChat">Whether the task has a chat; one without is only its layout of other panels.</param>
/// <param name="Directory">The folder chosen for a chat outside projects to work in, or null for the application's current directory;
/// a project chat works in its project's directory or <paramref name="Worktree"/>. Resolve it with <see cref="ConversationStore.GetDirectory"/>.</param>
/// <param name="Worktree">The linked git worktree of its project's repository a project chat works in, such as one its agent moved into to work
/// in parallel; null for the project's own directory. Changing the chat's project clears it.</param>
/// <param name="IsTaskCheckOff">Whether the user asked this chat never to suggest a new chat for a prompt that looks like a new task.</param>
/// <param name="Position">The task's place among its project's tasks, or the chats outside projects, once the user dragged one of them to another
/// place; null for a task started since, which lists above the placed ones, newest first. Changing the task's project clears it.</param>
/// <param name="IsArchived">Whether the chat is archived: it leaves the sidebar's list, its messages leave memory, and it comes back from its project's
/// archive, or when it is opened any other way.</param>
/// <param name="Emoji">The emoji that matches what the chat is about, picked by the model with its generated title and shown before the title; null until one
/// is picked, which a title the user chose keeps.</param>
/// <param name="IsCoordinator">Whether the chat is its project's coordinator: the one conversation the project opens on, whose agent starts and follows
/// the project's other chats as its threads.</param>
/// <param name="CoordinatorId">The coordinator that started this chat as one of its threads, which hears back when the thread's turns end; null for a
/// chat the user started.</param>
public sealed record ConversationInfo(
	Guid Id,
	SettingsProfile Profile,
	Guid? ProjectId,
	string Title,
	DateTimeOffset UpdatedAt,
	string? BackendSessionPath = null,
	string? Draft = null,
	bool IsPinned = false,
	bool IsTitleChosen = false,
	bool IsTitleGenerated = false,
	DateTimeOffset CreatedAt = default,
	bool HasChat = true,
	string? Directory = null,
	string? Worktree = null,
	bool IsTaskCheckOff = false,
	int? Position = null,
	bool IsArchived = false,
	string? Emoji = null,
	bool IsCoordinator = false,
	Guid? CoordinatorId = null );

/// <summary>Stores a conversation message and optional backend-defined rich JSON content.</summary>
public sealed record ConversationMessage(
	Guid Id,
	string Role,
	string Text,
	DateTimeOffset CreatedAt,
	JsonElement? RichContent = null );

/// <summary>Describes a subagent a conversation's agent started, as the sidebar lists it under the conversation and its view shows it.</summary>
/// <param name="Id">The subagent's identifier in the conversation's Omp session, which also names it.</param>
/// <param name="Agent">The kind of agent, such as <c>scout</c> or <c>task</c>.</param>
/// <param name="Status">Omp's status: <c>pending</c>, <c>running</c>, <c>completed</c>, <c>failed</c> or <c>aborted</c>.</param>
/// <param name="Task">The work the conversation's agent gave it.</param>
/// <param name="Activity">What it does now, or empty.</param>
/// <param name="Model">The model it runs on, or empty.</param>
/// <param name="Started">When it started, as the host saw it.</param>
/// <param name="Ended">When it ended, or null while it works.</param>
public sealed record ChatSubagent( string Id, string Agent, string Status, string Task, string Activity, string Model, DateTimeOffset Started, DateTimeOffset? Ended )
{
	/// <summary>Gets whether it still works: pending or running.</summary>
	[JsonIgnore]
	public bool IsActive => Status is "pending" or "running";
}

/// <summary>Identifies the account-pinned conversation restored or opened in a chat panel, and the host it lives on.</summary>
/// <param name="ConversationId">The conversation shown.</param>
/// <param name="Profile">The account profile the conversation is pinned to.</param>
/// <param name="ContinueTurn">Whether a module reload stopped the agent mid-turn, so the reopened chat asks it to carry on.</param>
/// <param name="Host">The paired host the conversation lives on, or null for This PC, so states saved before hosts read as This PC's and This PC's are written as before.</param>
public readonly record struct ConversationPanelInput( Guid ConversationId, SettingsProfile Profile, bool ContinueTurn = false,
	[property: JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )] string? Host = null );
