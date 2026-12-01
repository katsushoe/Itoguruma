# Itoguruma lifecycle hooks

[English](HOOKS.md) | [日本語](HOOKS.ja.md)

Itoguruma checks a shared inbox during the `SessionStart`, `UserPromptSubmit`, and `Stop` lifecycle events of Codex, and during the `UserPromptSubmit` event of Claude Code. Because checking on every prompt submission does not miss messages, the default Claude Code example omits the redundant `SessionStart` hook and the `Stop` hook, which would repeatedly block turn completion while messages remain unacknowledged. Hooks lease messages but do not acknowledge them automatically.

## Selecting the inbox

Pass exactly one inbox selector to `itoguruma hook`:

| Option | Inbox |
| :--- | :--- |
| `--project-inbox` | The enabled registered project whose ID is the name of the Git repository containing the working directory, in invariant lowercase. The working directory is read from `cwd` in the hook input, or the process directory when absent. Inside a `git worktree`, the main repository name is used. Outside a Git repository, the working directory's own name is used only when that directory contains `AGENTS.md` or `CLAUDE.md`, such as the shared CR area; parent directories are not used, so a folder such as `inbox/<project>` never selects another project's inbox. When the directory is outside a repository without those files, the name is not a valid Project ID, or no enabled project is registered, the hook prints nothing and exits with `0`. |
| `--agent <inboxAgentId>` | The specified inbox. |

The generated examples use `--project-inbox` with `--consumer-agent claude-code` for Claude Code and `--consumer-agent codex` for Codex, so one user-level hook per client shows each project's own inbox. Both clients pass `cwd` in the hook input. The context header names `agent_id` and `consumer_agent_id`, which are required with the message `leaseId` for acknowledgement. The MCP tool `get_hook_context` accepts the same selection through `working_directory` or `agent_id`.

## Generated examples

The installer writes `examples/codex-hooks.json` and `examples/claude-settings.json` below the installation directory. Merge the relevant event entries into an existing client configuration without overwriting unrelated hooks.

## Client behavior

| Event | Behavior |
| :--- | :--- |
| `SessionStart` | Adds newly leased inbox messages to the session context. |
| `UserPromptSubmit` | Checks the inbox when the user submits a prompt. |
| `Stop` | Returns exit code `2` when a new message requires the agent to continue. |

Hooks do not interrupt an idle client or start a new turn. Messages remain in SQLite while a client is stopped. After processing a message, acknowledge it with `ack_message` or:

```powershell
itoguruma ack --agent <inboxAgentId> --consumer-agent <consumerAgentId> --message <messageId> --lease-id <leaseId>
```

## Verification

Register the receiving agent, send a test message, and trigger a configured lifecycle event. Validate edited configuration files with a JSON parser. For MCP registration and troubleshooting, see [MCP_SETUP.md](MCP_SETUP.md).

## Troubleshooting

- **No context and exit code `0`:** This is expected when there are no leasable messages or `--project-inbox` cannot resolve an enabled project. Confirm the event is `UserPromptSubmit`, the hook input `cwd` points inside the intended Git repository (or, outside Git, at the project root that contains `AGENTS.md` or `CLAUDE.md`), that repository's Project ID is enabled (`itoguruma project list`), and the hook and server use the same database.
- **Server unreachable:** When the Itoguruma server cannot be reached, for example because it is stopped or still starting, the hook prints no context and exits `0`, so it never blocks the client's prompt or turn. It writes only a `[HookServerUnavailable]` warning to stderr. Undelivered messages stay in the database and are leased by the next hook run after the server recovers. Check the server at `http://127.0.0.1:47631/health`.
- **Hook command exits nonzero:** Capture the hook process exit code and stderr locally. The CLI writes a timestamped `[CommandFailure]` entry to stderr and returns `2`; use its exception details to distinguish invalid options, database access, and project-resolution failures. Do not paste credentials or private message bodies into shared logs.
- **Check the client configuration:** Validate the merged settings JSON, confirm the configured executable path still exists after an upgrade, and preserve unrelated hook entries. Restart Claude Code after changing its settings.
- **Reproduce outside Claude Code:** Send a JSON hook event to the same CLI and database configured for the client:

  ```powershell
  '{"hook_event_name":"UserPromptSubmit","cwd":"C:\\work\\my-project"}' | itoguruma hook --project-inbox --consumer-agent claude-code
  ```

  Output is empty with exit code `0` when there is no message. When a message appears, process it and acknowledge its `messageId` with the displayed inbox Agent ID, consumer Agent ID, and `leaseId`; unacknowledged messages become available again after the lease expires.
