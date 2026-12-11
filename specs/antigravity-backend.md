# Antigravity backend

| Field | Value |
|---|---|
| Version | 0.6.1 |
| Status | Living |
| Date | 2026-12-11 |

## Ownership

The `antigravity` plugin contributes the `antigravity` model backend, including image generation, through DotCraft's model backend extension point and a Desktop module that surfaces limit and verification notices above the Composer. The official local Antigravity CLI (`agy`) owns model transport, Google/Enterprise authentication and credential storage. DotCraft owns instructions, conversation state, tool declarations, approval and execution.

The plugin delegates login, refresh, credential storage and logout to the official CLI. It does not look up, read, link, copy or transport OAuth credential files, access the user's keyring, or call Google endpoints itself. This boundary does not make DotCraft's model-backend use equivalent to an independent Antigravity ACP agent under Google's terms.

## Workspace, agent and permission isolation

Each configured provider ID has a persistent CLI home under private plugin data (current-user ACL on Windows and `0700` on POSIX), shared across workspaces for that provider ID while keeping distinct configured providers isolated from one another. Login, model discovery, sampling, logout and quota queries use the same `HOME`/`USERPROFILE` and the CLI's default `.gemini/antigravity-cli` layout. ACP launches explicitly select that Gemini and application data directory. The plugin selects personal OAuth and profile-local file storage. Concurrent hosts sharing a provider profile may run discovery, quota queries and sampling in parallel, while sign-in, sign-out and profile settings updates serialize through short-lived cross-process file locks and propagate account changes via a non-secret epoch marker. It requires CLI 1.5.18 or newer in the 1.x series and never falls back to the terminal account or emulates SSH. Child processes keep proxy and TLS settings but do not inherit caller profile or authentication overrides or unrelated secrets.

Fixed settings in the private profile keep Antigravity in default mode with tool review, deny native commands, file reads and writes, and URL tools, disable JSON hooks and honor `allowAiCredits`. Each conversation run retains its own work directory and has:

- DotCraft's system instructions, tool-name mapping, required tool-choice guidance, JSON response-format guidance and relay isolation rules. The plugin supplies these instructions through its `dotcraft-relay` custom agent, which excludes default CLI components and exposes no native tools. It does not load agents or customizations from the user's real home or workspace.
- Only the run's authenticated loopback Streamable HTTP `dotcraft` MCP server is registered in the ACP session. The plugin supplies its URL and per-run Bearer header to both `session/new` and `session/resume`.

## Sampling and tool continuation

1. Sampling uses JSON-RPC over `agy acp --process-per-session --agent dotcraft-relay`. The requested model and reasoning effort are independent of model discovery. Before a new prompt, the run applies that selection using the native session's advertised ACP options, whether the effort is a separate option or part of the model value. A model or effort change between completed turns keeps the native session. A failed configuration request does not send the user prompt or discard a resumable conversation.
2. A cold session receives the current model-visible history from DotCraft, not the raw rollout. The first ACP prompt places role-tagged history before the current user input. The plugin sends the complete supplied history inline, including on tool-free summary requests. DotCraft selects the history to send; the plugin does not apply a second byte budget. Historical tool calls and results are evidence, not executable tool requests.
3. Attachments are sent as ACP content blocks in new, resumed, and steering prompts. An unsupported attachment fails before its prompt is sent. Attachments and history are not exposed through paths for the CLI to read.
4. ACP updates and prompt results project to provider-neutral text, reasoning, usage and finish reasons. Context occupancy uses the latest `usage_update.used` for the current session, independently of billing. ACP does not report the request's input count with that measurement. The host displays the measurement and uses model-visible history to decide when to compact. Without a window update the host estimates occupancy from history, not accumulated ACP billing. Billing uses the prompt result and includes cached input. At tool boundaries the plugin can report completed native generations early. It deducts those counts from the prompt result so each generation is counted once, including across a Steer handover. Generation speed uses output tokens and their matching native streaming duration, not tool time, first-output wait or output arrival times. When no matching timing is available, the plugin reports only usage.
5. When the model calls DotCraft tools, the MCP server holds the requests open, coalesces concurrent calls into a tool boundary, and returns their calls to DotCraft for approval and execution. The next sampling in the same turn returns matching results, including text, images and errors, to the prompt that requested them. That prompt keeps its model and effort until it completes. The plugin grants ACP dispatch permission only for the declared loopback MCP tools. It combines permission requests and updates for the same tool call before deciding, retains known fields across omitted or equivalent null values, and reevaluates explicit tool or target changes. An allowed tool can report completion without a prior permission request. Missing evidence does not grant permission or establish a violation. If the CLI ends the prompt after a rejection without continuing with an answer or a DotCraft tool, the plugin sends feedback for the rejected tools on the same session. A completion after refusal or a completion known to violate the tool policy stops the worker and makes its session ineligible for resume.
6. The backend advertises `ModelSteeringMode.AtNextBoundary`, so DotCraft delivers guidance without interrupting the active provider stream. If the ACP turn is waiting for tools, guidance (including inline ACP image blocks when advertised by the CLI's prompt capabilities) is sent as an additional native prompt and the original tool results follow on MCP. Steer does not send `session/cancel`. At a completed answer boundary, new input is sent as the next prompt on the same session.

When DotCraft exposes `SearchTools`, the same ACP session can discover and invoke additional tools. The MCP tool list stays fixed. A successful search returns newly activated tools and their input schemas, and the model calls them through the declared `dotcraft_call_discovered_tool` entry point. DotCraft receives each call under the actual target tool's name and handles approval and execution as usual. The entry point only accepts tools activated for the current turn, and the original ACP prompt receives the results without restarting or replaying the session.

Retained runs are scoped to provider, thread, context window and request kind. Live reuse requires matching instructions, original tool declarations, `allowAiCredits` and history prefix. Activating tools through `SearchTools` in the current turn does not change the original tool declarations. Compaction and non-turn requests end their run at the final result, and requests without conversation identity use isolated runs.

The request timeout bounds ACP setup and the wait for the first model output or tool activity of each sampling round. A user input echo does not count as model progress. Once progress arrives, generation can continue until it completes or the user stops it.

## Saved sessions

A completed turn with no pending tool calls saves a DotCraft checkpoint without stopping the worker or MCP endpoint. This lets the next matching turn resume even if the host exits without cleanup. Before sending a new prompt on the live session, the plugin removes that checkpoint so it cannot replay an input whose dispatch outcome is unknown.

Idle conversation runs remain live for `idleTimeoutSeconds` (default 900 seconds, up to 6 concurrent idle runs). Idle expiry, overflow or orderly host shutdown can shelve a run at a completed or confirmed interrupted boundary. A prompt still waiting for tools is active, not idle. Shelving stops the worker and MCP endpoint. Checkpoints are eligible for recovery for up to seven days (at most 64 shelved sessions per provider) and do not contain endpoint tokens. The CLI owns its conversation data in the persistent profile.

The next matching turn in the same workspace, provider, thread and context window reopens the saved native ID using `session/resume`. The worker reuses the run directory without copying the native database or replaying covered history. Native resume requires matching instructions, tool declarations, `allowAiCredits` and the full covered history prefix.

Stop sends `session/cancel` for the active ACP prompt. After the prompt acknowledges cancellation, the plugin removes pending relay calls and retains the worker and native session. Stop also cancels an ACP prompt that is parked at a DotCraft tool boundary. A new DotCraft turn never continues the old turn's pending MCP calls. If the CLI fails to confirm within a bounded interval, the plugin force-stops the worker and retains the run directory and accepted prompt checkpoint for the next resume. The next prompt sends the history after the accepted prompt and the new input. Assistant output and recorded tool results from the interrupted turn are evidence, not active tool calls.
A worker failure without a tool policy violation retains the latest valid recovery boundary, when available. The next compatible turn resumes the same native ID. A missing, incompatible or rejected session falls back to a cold run. An input whose dispatch outcome is unknown is not automatically resent. Authentication resets invalidate only that provider's saved sessions.

Thread forks and subagents receive their DotCraft-provided history in independent CLI conversations. Antigravity's interactive `/fork` does not provide a headless interface for branching an identified source at the required boundary. The plugin never resumes a parent conversation on behalf of a child.

## Image generation

The backend declares image generation with at most three reference images, so DotCraft can select an Antigravity provider for `image_gen.imagegen`. Each request runs a one-shot ACP session with the `dotcraft-imagegen` custom agent in a private run directory under the same profile. The agent excludes default CLI components, does not inherit customizations and exposes only the CLI's native `generate_image` tool. The session uses the profile's default chat model to call the tool, and the CLI chooses the image model. No MCP server is registered.

1. `generate_image` has no transparency option, so the plugin ignores a transparent background request.
2. The plugin decodes reference image data URLs into the run directory and lists their paths in the prompt. Antigravity reads them through `generate_image`.
3. The plugin allows a `generate_image` permission request only when its image paths are the run's reference files. Current CLI versions run `generate_image` without a permission request, so the plugin also checks each tool update. A call to any other tool, or a `generate_image` call with other image paths, stops the CLI and fails the request without returning an image. When the CLI does not ask first, this check happens after the tool has started, so it cannot prevent the CLI from reading the file.
4. The result is the newest image file directly inside `brain/<session id>/` in the profile's CLI directory. A turn that ends without a completed `generate_image` call or without that file fails with the agent's reply.

Image requests share admission and the request timeout with sampling. Quota and verification errors are classified as account limits only until `generate_image` starts, because later errors may come from the image model. Sign-in, sign-out and shutdown cancel running image requests. Each request removes its run directory when it ends and never saves a resumable session. The CLI keeps the conversation, including the generated image, in its profile.

## Account, model discovery and runtime metadata

- One `cli` authentication method (`Antigravity CLI account`) delegates credentials to `agy`.
- Executable lookup honors `executablePath`, `ANTIGRAVITY_COMMAND` / `AGY_CLI_PATH` / `ANTIGRAVITY_CLI_PATH` and `PATH` before probing standard per-OS install locations, including `%LOCALAPPDATA%\agy\bin\agy.exe` on Windows.
- The authentication status check verifies CLI presence (`Antigravity.CliNotFound`) and probes via `agy models` without reading credential contents. Only an explicit CLI authentication error from the probe reports `Antigravity.LoginRequired`. Timeouts and other failures report that status could not be checked. A failed probe leaves existing workers and saved sessions intact. Authenticated status is cached with single-flight execution for 60 seconds and invalidated on login, logout, peer-host account changes or unauthorized sampling failures.
- Sign-in probes fresh CLI status and completes immediately when already signed in. On an explicit sign-in requirement, account changes exclude new sampling and stop retained runs before launching `agy acp --login`. The plugin relays the Google sign-in link and optional one-time authorization code, then verifies sign-in by opening a fresh ACP session without sending a prompt. It never logs or persists the code or handles access/refresh tokens.
- Sign-out serializes with sign-in, quota queries and sampling admission and clears account-dependent state. It uses the ACP server's advertised logout method against the same private profile and does not send a model prompt or write credential files. Explicit Terms of Service suspension is reported separately from sign-in, verification, or quota errors and never retried as an authentication refresh.
- Model discovery parses `agy models`, grouping effort-suffixed slugs (`-low`, `-medium`, `-high`, `-xhigh`, `-max`) into one public model entry with `ModelReasoningSupport` while preserving exact CLI slugs per effort. `IProviderModelRuntimeResolver` projects model metadata, vision capability and context window bounds matching `agy` (`1_048_576` for Gemini/Orchestrator, `1_000_000` for Claude, `131_072` for GPT-OSS).

Verify each platform, architecture and CLI version with the official CLI in a separate test OS account. A fresh DotCraft profile must stay signed out when the terminal is signed in. DotCraft sign-in, restart, cross-workspace access and refresh must use its own profile, and sign-out must leave the terminal login intact.

## Quota, early failure detection and usage

- The usage endpoint reads subscription windows by default for signed-in providers running CLI 1.5.22 or newer, using official `agy usage --json` in the same profile. The plugin never copies credentials to a second CLI home. It caches the snapshot in memory for five minutes, serializes the query with account changes and clears the snapshot when signing in or out. Limit errors observed from model requests remain available when subscription windows are unavailable. Account quota is separate from per-turn ACP token accounting.
- Error messages from `result.error`, `stderr` and the worker's own log classify `RESOURCE_EXHAUSTED` / `Individual quota reached` (`quota_reached`), `AI credits balance is too low` (`credits_exhausted`) and `VALIDATION_REQUIRED` (`validation_required` with extracted `https://accounts.google.com/...` verification link), updating account limit state to avoid retry loops and surfacing banners in Desktop.

## Desktop module

The Desktop module adds `composer.before` exclusively for providers with `backendId === "antigravity"` to show quota-reached, AI-credits-exhausted and Google account verification banners using `provider/auth/usage`. The module checks usage on mount and turn completion or failure, without periodic polling.

## Run lifetime

Cancellation, abandoned streams and account changes release child process trees, loopback MCP listeners, pending tool calls and unsaved private run directories. The plugin reaps recorded orphan workers before removing unsaved run directories at startup or reopening a saved run. Startup retires checkpoints in unsupported formats after acquiring their run leases. Old quota and status probe directories have no lease or worker record, so startup only removes those with plugin-generated names that are older than 24 hours. Cleanup does not follow links. The plugin does not migrate CLI databases or credentials from other profiles. Existing DotCraft thread history can seed a cold run.
