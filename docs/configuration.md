# Configure Gemini Sidekick

The server reads its configuration from environment variables. In Claude Desktop, the extension's settings cover the agent path, the default permission level, the default model, the default thinking level, and the API key. In Claude Code, set them in your user environment, because the plugin's server inherits the environment of Claude Code.

| Variable | Default | Purpose |
|---|---|---|
| `GEMINI_SIDEKICK_AGY_PATH` | `agy` | Agent executable, as a name on `PATH` or a full path |
| `GEMINI_SIDEKICK_AGY_ARGS` | `acp` | Arguments that start the agent in ACP mode |
| `GEMINI_SIDEKICK_AGY_DATA_DIR` | `gemini-sidekick` | Agent data directory under `~/.gemini` where the server writes the settings that make Antigravity ask for permission. Must be a plain folder name that Antigravity doesn't use itself; if the server can't prepare the directory, it starts no task. `none` leaves Antigravity's own settings in use, which disables that safeguard. Custom `GEMINI_SIDEKICK_AGY_ARGS` also disable it unless you set this variable. While it's disabled, `gemini_status` and each task result show a warning. |
| `GEMINI_SIDEKICK_AUTH_METHOD` | `oauth-personal` | ACP sign-in method. `oauth-personal` and `oauth-business` sign in with Google in the browser when the agent asks. `gemini-api-key` and `agent-platform` sign in as soon as the agent starts; see [Sign in with an API key](#sign-in-with-an-api-key) |
| `GEMINI_SIDEKICK_API_KEY` | None | Gemini API key for the `gemini-api-key` method, which it selects unless `GEMINI_SIDEKICK_AUTH_METHOD` says otherwise |
| `GEMINI_SIDEKICK_STATE_DIR` | `%LOCALAPPDATA%\gemini-sidekick` on Windows, `~/Library/Application Support/gemini-sidekick` on macOS, `~/.local/share/gemini-sidekick` on Linux | Directory of `gemini-sidekick-sessions.json`, the list of sessions that the server can resume after a restart. `none` keeps the list in memory only |
| `GEMINI_SIDEKICK_DEFAULT_PERMISSION` | `read-only` | Permission level for tasks that don't specify one |
| `GEMINI_SIDEKICK_DEFAULT_MODEL` | Agent's current model | Model for tasks that don't specify one |
| `GEMINI_SIDEKICK_DEFAULT_THINKING` | Agent's current level | Thinking level for new sessions that don't specify one, such as `low` or `high` |
| `GEMINI_SIDEKICK_DEFAULT_WAIT` | `240` | Seconds that a blocking delegation waits |
| `GEMINI_SIDEKICK_SESSION_IDLE` | `1800` | Seconds after which the server asks the agent to release a session that no task uses |
| `GEMINI_SIDEKICK_ASK_USER` | Off | `1` makes a background task ask you before the server denies an operation. Experimental; see [Permission levels](permissions.md#ask-you-instead-of-denying-experimental) |
| `GEMINI_SIDEKICK_ASK_USER_WAIT` | `300` | Seconds that a task waits for your answer |
| `GEMINI_SIDEKICK_START_TIMEOUT` | `120` | Seconds to wait for the agent to start |
| `GEMINI_SIDEKICK_LOGIN_WAIT` | `120` | Seconds that a delegation waits for you to complete the Google sign-in |
| `GEMINI_SIDEKICK_LOG_LEVEL` | `info` | `warn`, `info`, `debug`, or `trace` |
| `GEMINI_SIDEKICK_LOG_FILE` | None | File that receives a copy of the log |

## Sign in with another Google account

Antigravity keeps one sign-in for your user on the computer. To change the account, sign out and let the next task open the browser for the new sign-in:

```bash
gemini-sidekick logout
```

The Antigravity app and other tools that use the Antigravity CLI share that sign-in, so the command signs them out too. It asks before it does so; `--yes` skips the question.

## Sign in with an API key

By default, Antigravity uses your Google sign-in, and the usage counts against your Antigravity plan. To use a Gemini API key instead, which bills the requests to its Google Cloud project, set `GEMINI_SIDEKICK_API_KEY` to a key from [Google AI Studio](https://aistudio.google.com/apikey). The server passes the key to `agy` through the environment of the agent process, as `GEMINI_API_KEY`, and never writes it to a request, a log, or a result. Your Google sign-in stays as it is for your other Antigravity sessions.

To use Gemini Enterprise Agent Platform, formerly Vertex AI, set `GEMINI_SIDEKICK_AUTH_METHOD` to `agent-platform`, set `GOOGLE_CLOUD_PROJECT` and `GOOGLE_CLOUD_LOCATION`, and sign in with `gcloud auth application-default login`.

With an API key, Antigravity can start a session with another model than with your Google sign-in. To choose it, set `GEMINI_SIDEKICK_DEFAULT_MODEL`, or have Claude pass `model`.

Antigravity accepts any API key at sign-in and checks it with the first request. A task with an invalid key fails, and the result says that the service rejected the key.
