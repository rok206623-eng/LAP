# LAP — Local AI Platform

**A local-first AI platform for Windows.**

LAP brings local AI inference, conversations, AI agents, image generation and music generation together in one desktop application.

The project is built around local execution and user control. Cloud AI is available as an optional compatibility mode, not a requirement.

## Screenshots

### Chat
![LAP Chat](docs/images/chat.png)

### Image and Music Generation
![LAP Generation](docs/images/image-generation.png)

### Settings
![LAP Settings](docs/images/settings.png)

## Features

### 💬 Chat
- Chat with locally running language models.
- Streaming responses.
- Reasoning support for models that expose reasoning output.
- Conversation history stored locally.
- Edit messages and regenerate responses.
- Markdown rendering, code blocks and copy actions.
- Token and generation speed statistics when provided by the engine.

### 🧠 AI Agent
- Tool-based agent capable of working with files and executing tasks.
- File reading, writing and editing within configured allowed directories.
- PowerShell integration with command restrictions and permission controls.
- Extended tools for code editing, searching and task management.
- Optional web search and webpage retrieval.
- Optional desktop interaction tools, including mouse and keyboard input, application launching and screenshots.
- Conversation-specific agent history and context management.

Agent permissions and available capabilities can be configured by the user.

### 🎨 Image Generation
- Integration with **stable-diffusion.cpp** through `sd-server`.
- Embedded image-generation Web UI using WebView2.
- Image generation and upscaling tools available to the Agent.
- Generated images can be saved locally.

### 🎵 Music Generation
- Local music generation through **ACE-Step C++** (`ace-server`).
- Music generation can be requested through the Agent.
- Generated audio is saved locally and can be played from chat attachments.

### ⚙️ Model and Server Management
- Local and Cloud connection modes.
- llama.cpp integration through its OpenAI-compatible HTTP API.
- Configuration of model launch parameters.
- Separate management of text, image and music generation servers.
- Configurable server coordination.
- Application logs and server status information.

### ☁️ Optional Cloud Mode
- OpenAI-compatible API integration.
- API keys stored using Windows DPAPI.
- Local models are not required when using Cloud mode.
- Cloud support is optional. LAP is designed primarily for local inference.

### 🎛️ Interface
- Dark and light themes.
- Multiple accent colors.
- Adjustable interface scale and chat text size.
- Persistent conversations and application settings.

## Technology Stack

- **C# / .NET 10**
- **WPF**
- **SQLite**
- **llama.cpp**
- **stable-diffusion.cpp**
- **ACE-Step C++**
- **WebView2**
- OpenAI-compatible HTTP APIs

## Requirements

- Windows 10/11 (64-bit).
- .NET 10 SDK for building from source.
- Visual Studio 2026 or another compatible .NET development environment.
- Microsoft Edge WebView2 Runtime for embedded web interfaces.

Actual hardware requirements depend on the models and engines you choose. Local AI models can require substantial RAM, VRAM and disk space.

**Important:** LAP does not bundle language, image or music models, or the external inference engines. They must be installed and configured separately.

## Building from Source

Clone the repository:

```powershell
git clone https://github.com/rok206623-eng/LAP.git
cd LAP
```

Build the solution:

```powershell
dotnet build LAP.slnx -c Release
```

Run the application:

```powershell
dotnet run --project LAP.APP/LAP.App.csproj
```

The repository contains the main solution and a separate solution for local Agent smoke tests.

## External Engines

LAP integrates with external inference engines rather than bundling them into the application.

You need to configure the executable paths, model directories and server settings in LAP before using the corresponding functionality.

| Engine | Purpose |
|---|---|
| llama.cpp | Local language model inference |
| stable-diffusion.cpp (`sd-server`) | Image generation |
| ACE-Step C++ (`ace-server`) | Music generation |

## Project Status

LAP is under active development.

The source code is available on GitHub. Packaged binaries and a convenient installation process may be provided separately in the future.

For the latest changes, see [CHANGELOG.md](CHANGELOG.md).

## Contributing

Suggestions, bug reports and feature requests are welcome.

Please use GitHub Issues to report problems or discuss improvements.

## Repository

[https://github.com/rok206623-eng/LAP](https://github.com/rok206623-eng/LAP)

---

*LAP — Local AI Platform. Built around local AI, user control and extensibility.*
