# Install Gemini Sidekick

This page covers the ways to install Gemini Sidekick beyond the two in the [README](../README.md#install): how to verify a download, what to do about the warnings for unsigned executables, how to register the server without the plugin, and how to check the setup.

## Verify a download

To verify a download, compare its SHA-256 hash with the one in `SHA256SUMS.txt`, on the [releases page](https://github.com/OrihuelaConde/gemini-sidekick/releases/latest).

## Run the unsigned executables

The executables aren't code-signed, so your system may warn you the first time that you run a downloaded file:

- **Windows:** If Microsoft Defender SmartScreen shows "Windows protected your PC", click **More info**, and then click **Run anyway**.
- **macOS:** If macOS says that it can't verify the developer of a downloaded executable, remove the quarantine attribute with `xattr -d com.apple.quarantine PATH_TO_EXECUTABLE`.

The Claude Code plugin doesn't trigger these warnings, because Claude Code installs it with Git.

## Choose the download for your Mac

To check which Mac you have, choose **Apple menu > About This Mac**. A **Chip** line that starts with Apple, such as Apple M2, means Apple Silicon. A **Processor** line that names Intel means an Intel processor.

## Register the server in Claude Code without the plugin

To register only the server, without the skills, follow these steps:

1. Download the archive for your system from the table in the [README](../README.md#install), and extract it to a folder that you keep.
2. Run the following command:

   ```bash
   claude mcp add gemini-sidekick -- PATH_TO_EXECUTABLE
   ```

   Replace `PATH_TO_EXECUTABLE` with the full path of `gemini-sidekick` (or `gemini-sidekick.exe` on Windows) in that folder.

## Check the setup

To verify that the server can reach Antigravity, run the `doctor` command of the executable. This applies to a manual installation, where you know the path of the executable. With the Claude Code plugin or the Claude Desktop extension, ask Claude to call `gemini_status` instead, which makes the same checks.

```bash
gemini-sidekick doctor
```

The command finds `agy`, starts the ACP agent, and creates a session. If the agent needs a sign-in, it opens a browser window. The first start of the agent can take up to a minute.

To test a full round trip, send a prompt:

```bash
gemini-sidekick doctor --prompt "Say hello in one sentence"
```

## Use the copy of `agy` that T3 Code installs

If you use T3 Code on Windows and haven't installed the Antigravity CLI, the server finds the copy of `agy` that T3 Code keeps under `%USERPROFILE%\.t3\tools\antigravity-acp`. That copy moves when T3 Code updates, so install the Antigravity CLI for a stable setup.
