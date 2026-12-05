# Jarvis

**A self-hosted voice assistant with a web interface and native clients.**

Ask a question, set a reminder, or invoke a configured integration. The brain routes built-in skills, while a separate speech service handles transcription and synthesis. Native clients add device capabilities, depending on platform and permissions.

[Try the animated reminder demo](https://project-workflow-demos.vercel.app/#jarvis)

[![Jarvis showing a completed reminder workflow](docs/demo-preview.png)](https://project-workflow-demos.vercel.app/#jarvis)

## Start the web assistant

Install Docker with Compose. The speech container needs several GB of memory and disk for its models. It can download models on first use.

```sh
cp .env.example .env
openssl rand -hex 32
```

In `.env`, choose `OWNER_USER` and a strong `OWNER_PASSWORD`. Paste the generated value as `SESSION_SECRET`. Then run:

```sh
docker compose up --build -d
curl -fsS http://127.0.0.1:8080/healthz
```

Open [Jarvis](http://127.0.0.1:8080), sign in, and type “Remind me to check the oven in 15 minutes.” To access the assistant from another device, use your own private HTTPS origin or an SSH tunnel to port 8080.

## Connect a native client

| Client | Build and configure |
| --- | --- |
| Android | Install JDK 17, Gradle 8.14.3 and Android SDK platforms 35 and 36. From `android/`, run `gradle assembleDebug -PjarvisUrl=https://jarvis.example.invalid`, replacing the example origin. Some features require permissions on the device. Advanced call-audio features require explicitly pairing wireless debugging on your own Android device. |
| Windows | Use .NET 10 SDK, WebView2 Runtime and the Microsoft Visual C++ Redistributable for your architecture. Set the per-user `JARVIS_URL` environment variable to your origin before launching. Build with `dotnet publish windows/Jarvis.csproj -c Release -r win-x64`. |

For Windows wake-word support, use the three pinned ONNX models listed in [the Android build inputs](android/app/build.gradle.kts). Download those exact upstream files, verify the SHA-256 values, and put them in `windows/wake/` before publishing. See the upstream model terms before redistributing binaries.

Configure `-PtrustedDownloadPrefix=https://downloads.example.invalid/jarvis` only if you operate a download source for the Android client. The app allows HTTPS download URLs under that prefix. Build, sign and distribute binaries with your own keys. See [the native interface](docs/NATIVE.md) for bridge details.

## Optional integrations

| Integration | Setup |
| --- | --- |
| Ollama | Run Ollama where the brain container can reach it. Set `OLLAMA_URL` and `LOCAL_MODEL`. |
| OpenAI-compatible provider | Set `FREELLM_URL` and `FREELLM_API_KEY` for your own compatible gateway, or configure supported providers in the web interface. |
| Mail | Configure an n8n mail workflow and its shared request token in Jarvis settings. The adapter sends `x-jarvis-token` and routes such as `gmail1-get`, `gmail2-list` and `smtp-send`. Set `JARVIS_SMTP_FROM`, `JARVIS_SMTP_SENDER`, and optionally `JARVIS_MAIL_SIGNATURE` for your own mailbox. |
| Resume generation, media and clipboard | Supply your own reachable `RESUME_URL`, `RESUME_WEB`, `ENCORE_URL`, `JELLYFIN_URL`, or `CLIPVAULT_URL` when you operate those services. |
| Coolify | Configure a scoped API token and `JARVIS_COOLIFY_API` only if you want to enable that integration. |

Keep `.env`, session data, recording and transcript storage, and provider credentials private. Use permissioned devices and obtain consent before recording or translating calls.

## License

A project-wide license has yet to be selected. The upstream models, libraries and runtimes retain their own licenses.
