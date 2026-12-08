# Gemini Sidekick and the Antigravity terms of service

The [Antigravity additional terms](https://antigravity.google/terms) permit this design. Clause 6 allows running the unmodified Antigravity harness through its supported interfaces, and names "calling it as a tool or subagent from another harness" as a permitted use, along with wrapping it through the Agent Client Protocol.

The same clause prohibits three things. Gemini Sidekick is built to stay clear of each one:

| The terms prohibit | What Gemini Sidekick does |
|---|---|
| Using Antigravity credentials, such as OAuth tokens, in third-party software outside the official runtime | It never reads, stores, or forwards Antigravity's credentials. `agy` performs the Google sign-in and keeps the tokens. A Gemini API key that you set goes only to `agy`, through its environment. |
| Modifying or bypassing the runtime, or using the harness as a raw model proxy for an external agent loop or inference backend | It starts the unmodified `agy acp` binary and delegates whole tasks. Antigravity runs its own agent loop with its own tools, system prompt, and sandbox. The server exposes no completion-style interface and no way to turn the agent's tools off. |
| Sharing, pooling, or reselling individual entitlements across users | It runs on your computer with your own sign-in, for a single user. |

Keep your own usage inside those limits. Delegate tasks for the agent to carry out, and don't script the tools into a loop that uses Gemini as a text-generation backend for another agent.

According to the terms, a violation can lead to a suspension of Antigravity access, with an appeal path, and doesn't affect the rest of the Google account. This section describes the project's design and isn't legal advice. Read the terms yourself, because they change.
