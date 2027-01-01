using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using LAP.Agent;

namespace LAP.APP.Services;

/// <summary>
/// Тестовые инструменты управления ПК для Agent: мышь, клавиатура, запуск программ
/// и снимки экрана. Работают только в Windows; действия меняют реальный рабочий стол,
/// поэтому политика требует подтверждения (если не включено авторазрешение).
/// </summary>
public static class ComputerTools
{
    public const string DesktopInputToolName = "DesktopInput";
    public const string OpenApplicationToolName = "OpenApplication";
    public const string ScreenshotToolName = "TakeScreenshot";

    public static readonly IReadOnlyList<string> AllToolNames = Array.AsReadOnly(new[]
    {
        DesktopInputToolName,
        OpenApplicationToolName,
        ScreenshotToolName
    });

    public static IReadOnlyList<IAgentTool> CreateTools(string workspacePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        return Array.AsReadOnly<IAgentTool>(new IAgentTool[]
        {
            new DesktopInputTool(),
            new OpenApplicationTool(workspacePath),
            new ScreenshotTool(workspacePath)
        });
    }

    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // ------------------------------------------------------------------
    // Windows API
    // ------------------------------------------------------------------

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventWheel = 0x0800;
    private const uint Srccopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, int data, UIntPtr extraInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr deviceContext);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr deviceContext);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr deviceContext, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr deviceContext, IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint rasterOperation);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr deviceContext);

    // ------------------------------------------------------------------
    // DesktopInput
    // ------------------------------------------------------------------

    private sealed class DesktopInputTool : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{
              "action":{"type":"string","enum":["move_mouse","click","double_click","right_click","middle_click","scroll","type_text","press_key","hotkey"],"description":"Action to perform on the real desktop."},
              "x":{"type":"integer","description":"Screen X coordinate in pixels for mouse actions."},
              "y":{"type":"integer","description":"Screen Y coordinate in pixels for mouse actions."},
              "text":{"type":"string","description":"Text to type for type_text (Unicode)."},
              "key":{"type":"string","description":"Key name for press_key, e.g. Enter, Tab, Esc, F5, Up, Left, A."},
              "keys":{"type":"string","description":"Key combination for hotkey, e.g. ctrl+c, ctrl+shift+esc, win+r."},
              "amount":{"type":"integer","description":"Wheel delta for scroll (negative scrolls down, default -120)."}
            },"required":["action"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            DesktopInputToolName,
            "Test tool: controls the Windows mouse and keyboard. move_mouse moves the cursor; click/double_click/right_click/middle_click click at x,y (or current cursor position); scroll scrolls the wheel; type_text types text into the focused window; press_key sends one key; hotkey sends a combination like ctrl+s. Requires user approval unless auto-approve is enabled.",
            Schema);

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureWindows();
            if (arguments.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Tool arguments must be a JSON object.", nameof(arguments));

            string action = RequiredString(arguments, "action").Trim().ToLowerInvariant();
            switch (action)
            {
                case "move_mouse":
                    MoveTo(RequireCoordinate(arguments, "x"), RequireCoordinate(arguments, "y"));
                    break;
                case "click":
                case "double_click":
                case "right_click":
                case "middle_click":
                    MoveIfSpecified(arguments);
                    int count = action == "double_click" ? 2 : 1;
                    for (int i = 0; i < count; i++)
                    {
                        if (i > 0)
                            await Task.Delay(60, cancellationToken).ConfigureAwait(false);
                        Click(action);
                    }
                    break;
                case "scroll":
                    int amount = OptionalInt(arguments, "amount", -120);
                    MoveIfSpecified(arguments);
                    mouse_event(MouseEventWheel, 0, 0, amount, UIntPtr.Zero);
                    break;
                case "type_text":
                    await TypeTextAsync(RequiredString(arguments, "text", allowEmpty: false), cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case "press_key":
                    SendKey(ParseVirtualKey(RequiredString(arguments, "key")), down: true);
                    SendKey(ParseVirtualKey(RequiredString(arguments, "key")), down: false);
                    break;
                case "hotkey":
                    await SendHotkeyAsync(RequiredString(arguments, "keys"), cancellationToken)
                        .ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentException(
                        $"Unsupported action '{action}'. Use move_mouse, click, double_click, right_click, middle_click, scroll, type_text, press_key or hotkey.",
                        nameof(arguments));
            }

            return JsonSerializer.Serialize(new
            {
                ok = true,
                action,
                cursor_x = GetCursorX(),
                cursor_y = GetCursorY()
            }, OutputJsonOptions);
        }

        private static void EnsureWindows()
        {
            if (!OperatingSystem.IsWindows())
                throw new NotSupportedException("Desktop control is only supported on Windows.");
        }

        private static void MoveTo(int x, int y)
        {
            if (!SetCursorPos(x, y))
                throw new IOException($"Could not move the cursor to {x},{y}.");
        }

        private static void MoveIfSpecified(JsonElement arguments)
        {
            if (arguments.TryGetProperty("x", out _) && arguments.TryGetProperty("y", out _))
                MoveTo(RequireCoordinate(arguments, "x"), RequireCoordinate(arguments, "y"));
        }

        private static void Click(string action)
        {
            uint down;
            uint up;
            switch (action)
            {
                case "right_click":
                    down = MouseEventRightDown;
                    up = MouseEventRightUp;
                    break;
                case "middle_click":
                    down = MouseEventMiddleDown;
                    up = MouseEventMiddleUp;
                    break;
                default:
                    down = MouseEventLeftDown;
                    up = MouseEventLeftUp;
                    break;
            }

            mouse_event(down, 0, 0, 0, UIntPtr.Zero);
            mouse_event(up, 0, 0, 0, UIntPtr.Zero);
        }

        private static async Task TypeTextAsync(string text, CancellationToken cancellationToken)
        {
            if (text.Length > 4_000)
                throw new ArgumentException("text is too long (maximum 4000 characters).", nameof(text));

            int sent = 0;
            foreach (char character in text)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (character == '\r')
                    continue;
                if (character == '\n')
                {
                    SendKey(0x0D, down: true);
                    SendKey(0x0D, down: false);
                }
                else
                {
                    SendUnicodeCharacter(character);
                }

                sent++;
                if (sent % 32 == 0)
                    await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            }
        }

        private static void SendUnicodeCharacter(char character)
        {
            var inputs = new Input[2];
            inputs[0].Type = InputKeyboard;
            inputs[0].Data.Keyboard = new KeyboardInput
            {
                ScanCode = character,
                Flags = KeyEventUnicode
            };
            inputs[1].Type = InputKeyboard;
            inputs[1].Data.Keyboard = new KeyboardInput
            {
                ScanCode = character,
                Flags = KeyEventUnicode | KeyEventKeyUp
            };

            if (SendInput(2, inputs, Marshal.SizeOf<Input>()) != 2)
                throw new IOException("Could not send keyboard input.");
        }

        private static void SendKey(ushort virtualKey, bool down)
        {
            var input = new Input
            {
                Type = InputKeyboard,
                Data = new InputUnion
                {
                    Keyboard = new KeyboardInput
                    {
                        VirtualKey = virtualKey,
                        Flags = down ? 0u : KeyEventKeyUp
                    }
                }
            };

            if (SendInput(1, new[] { input }, Marshal.SizeOf<Input>()) != 1)
                throw new IOException("Could not send keyboard input.");
        }

        private static async Task SendHotkeyAsync(string combination, CancellationToken cancellationToken)
        {
            string[] parts = combination
                .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
                throw new ArgumentException("keys cannot be empty.", nameof(combination));

            var modifiers = new List<ushort>();
            for (int i = 0; i < parts.Length - 1; i++)
                modifiers.Add(ParseModifier(parts[i]));
            ushort key = ParseVirtualKey(parts[^1]);

            foreach (ushort modifier in modifiers)
                SendKey(modifier, down: true);
            await Task.Delay(15, cancellationToken).ConfigureAwait(false);
            SendKey(key, down: true);
            SendKey(key, down: false);
            await Task.Delay(15, cancellationToken).ConfigureAwait(false);
            for (int i = modifiers.Count - 1; i >= 0; i--)
                SendKey(modifiers[i], down: false);
        }

        private static ushort ParseModifier(string name) =>
            name.Trim().ToLowerInvariant() switch
            {
                "ctrl" or "control" => 0xA2,
                "shift" => 0xA0,
                "alt" => 0xA4,
                "win" or "windows" or "meta" => 0x5B,
                _ => throw new ArgumentException($"Unknown modifier '{name}'. Use ctrl, shift, alt or win.")
            };

        private static ushort ParseVirtualKey(string name)
        {
            string key = name.Trim();
            if (key.Length == 0)
                throw new ArgumentException("Key name cannot be empty.", nameof(name));

            string lower = key.ToLowerInvariant();
            if (lower.Length == 1)
            {
                char character = char.ToUpperInvariant(lower[0]);
                if (character is >= 'A' and <= 'Z' or >= '0' and <= '9')
                    return character;
            }

            if (lower is "f1" or "f2" or "f3" or "f4" or "f5" or "f6" or "f7" or "f8" or "f9" or "f10" or "f11" or "f12")
                return (ushort)(0x70 + int.Parse(lower[1..], CultureInfo.InvariantCulture) - 1);

            return lower switch
            {
                "enter" or "return" => 0x0D,
                "tab" => 0x09,
                "esc" or "escape" => 0x1B,
                "space" => 0x20,
                "backspace" or "bksp" => 0x08,
                "delete" or "del" => 0x2E,
                "insert" or "ins" => 0x2D,
                "home" => 0x24,
                "end" => 0x23,
                "pageup" or "pgup" => 0x21,
                "pagedown" or "pgdn" => 0x22,
                "left" => 0x25,
                "up" => 0x26,
                "right" => 0x27,
                "down" => 0x28,
                "win" or "windows" or "lwin" => 0x5B,
                "ctrl" or "control" => 0x11,
                "shift" => 0x10,
                "alt" => 0x12,
                "capslock" => 0x14,
                "printscreen" or "prtsc" => 0x2C,
                "minus" => 0xBD,
                "plus" => 0xBB,
                "comma" => 0xBC,
                "period" => 0xBE,
                "slash" => 0xBF,
                "backslash" => 0xDC,
                "semicolon" => 0xBA,
                "quote" => 0xDE,
                "grave" => 0xC0,
                "bracketleft" => 0xDB,
                "bracketright" => 0xDD,
                _ => throw new ArgumentException($"Unknown key '{name}'.")
            };
        }

        private static int GetCursorX() => GetCursorPos(out Point point) ? point.X : 0;
        private static int GetCursorY() => GetCursorPos(out Point point) ? point.Y : 0;
    }

    // ------------------------------------------------------------------
    // OpenApplication
    // ------------------------------------------------------------------

    private sealed class OpenApplicationTool(string workspacePath) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Executable name (e.g. notepad) or full path to a program or document."},
              "arguments":{"type":"string","description":"Optional command-line arguments."},
              "working_directory":{"type":"string","description":"Optional working directory."}
            },"required":["path"],"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            OpenApplicationToolName,
            "Test tool: launches a program or opens a document on the user's PC through the Windows shell. Requires user approval unless auto-approve is enabled.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows())
                throw new NotSupportedException("Launching programs is only supported on Windows.");
            if (arguments.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Tool arguments must be a JSON object.", nameof(arguments));

            string path = RequiredString(arguments, "path").Trim();
            string? argumentsText = OptionalString(arguments, "arguments");
            string? workingDirectory = OptionalString(arguments, "working_directory");
            if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
                workingDirectory = workspacePath;

            var startInfo = new ProcessStartInfo
            {
                FileName = path,
                Arguments = argumentsText ?? string.Empty,
                WorkingDirectory = workingDirectory,
                UseShellExecute = true
            };

            Process? process = Process.Start(startInfo);
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                started = true,
                path,
                process_id = process?.Id
            }, OutputJsonOptions));
        }
    }

    // ------------------------------------------------------------------
    // TakeScreenshot
    // ------------------------------------------------------------------

    private sealed class ScreenshotTool(string workspacePath) : IAgentTool
    {
        private const string Schema = """
            {"type":"object","properties":{
              "region":{"type":"string","enum":["primary","all"],"description":"primary (default) captures the primary screen; all captures the whole virtual desktop."}
            },"additionalProperties":false}
            """;

        public AgentToolDefinition Definition { get; } = new(
            ScreenshotToolName,
            "Test tool: takes a PNG screenshot of the screen, saves it to the Agent workspace (Screenshots folder) and shows it in the chat. Returns the image path, size, active window title and cursor position. Use it to check what is on screen after desktop actions; the current text model cannot see pixels, so describe the result to the user.",
            Schema);

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows())
                throw new NotSupportedException("Screen capture is only supported on Windows.");
            if (arguments.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Tool arguments must be a JSON object.", nameof(arguments));

            string region = (OptionalString(arguments, "region") ?? "primary").Trim().ToLowerInvariant();
            if (region is not ("primary" or "all"))
                throw new ArgumentException("region must be 'primary' or 'all'.", nameof(arguments));

            bool allScreens = region == "all";
            int originX = allScreens ? GetSystemMetrics(76) : 0;
            int originY = allScreens ? GetSystemMetrics(77) : 0;
            int width = allScreens ? GetSystemMetrics(78) : GetSystemMetrics(0);
            int height = allScreens ? GetSystemMetrics(79) : GetSystemMetrics(1);
            if (width <= 0 || height <= 0)
                throw new IOException("Could not determine screen size.");

            string directory = Path.Combine(workspacePath, "Screenshots");
            Directory.CreateDirectory(directory);
            string filePath = Path.Combine(
                directory,
                $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
            if (File.Exists(filePath))
                filePath = Path.Combine(directory, $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.png");

            CaptureToPng(filePath, originX, originY, width, height);

            return Task.FromResult(JsonSerializer.Serialize(new
            {
                success = true,
                image_path = filePath,
                width,
                height,
                region,
                active_window = GetActiveWindowTitle(),
                cursor_x = GetCursorPos(out Point point) ? point.X : 0,
                cursor_y = point.Y
            }, OutputJsonOptions));
        }

        private static void CaptureToPng(string filePath, int x, int y, int width, int height)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                throw new IOException("Could not access the screen device context.");

            IntPtr memoryDc = IntPtr.Zero;
            IntPtr bitmap = IntPtr.Zero;
            IntPtr previous = IntPtr.Zero;
            try
            {
                memoryDc = CreateCompatibleDC(screenDc);
                if (memoryDc == IntPtr.Zero)
                    throw new IOException("Could not create a memory device context.");

                bitmap = CreateCompatibleBitmap(screenDc, width, height);
                if (bitmap == IntPtr.Zero)
                    throw new IOException("Could not create a bitmap for the screenshot.");

                previous = SelectObject(memoryDc, bitmap);
                if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, x, y, Srccopy | CaptureBlt))
                    throw new IOException("Could not copy the screen image.");

                BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                    bitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using FileStream stream = File.Create(filePath);
                encoder.Save(stream);
            }
            finally
            {
                if (memoryDc != IntPtr.Zero && previous != IntPtr.Zero)
                    SelectObject(memoryDc, previous);
                if (bitmap != IntPtr.Zero)
                    DeleteObject(bitmap);
                if (memoryDc != IntPtr.Zero)
                    DeleteDC(memoryDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private static string GetActiveWindowTitle()
        {
            IntPtr window = GetForegroundWindow();
            if (window == IntPtr.Zero)
                return string.Empty;
            var builder = new StringBuilder(256);
            int length = GetWindowText(window, builder, builder.Capacity);
            return length > 0 ? builder.ToString(0, length) : string.Empty;
        }
    }

    // ------------------------------------------------------------------
    // Аргументы JSON
    // ------------------------------------------------------------------

    private static string RequiredString(JsonElement arguments, string propertyName, bool allowEmpty = false)
    {
        if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"Missing string argument '{propertyName}'.");
        }

        string? result = value.GetString();
        if (result is null || (!allowEmpty && string.IsNullOrWhiteSpace(result)))
            throw new ArgumentException($"Argument '{propertyName}' cannot be empty.");
        return result;
    }

    private static string? OptionalString(JsonElement arguments, string propertyName)
    {
        if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"Argument '{propertyName}' must be a string.");
        return value.GetString();
    }

    private static int RequireCoordinate(JsonElement arguments, string propertyName)
    {
        if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out int result))
        {
            throw new ArgumentException($"Argument '{propertyName}' must be an integer.");
        }

        return result;
    }

    private static int OptionalInt(JsonElement arguments, string propertyName, int defaultValue)
    {
        if (!arguments.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return defaultValue;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
            throw new ArgumentException($"Argument '{propertyName}' must be an integer.");
        return result;
    }
}

/// <summary>
/// Политика тестовых инструментов ПК: каждый вызов требует подтверждения пользователя.
/// Авторазрешение (AutoApproveAgentPermissionPolicy) может снять подтверждение, запрет Deny сохраняется.
/// </summary>
internal sealed class ComputerUseAgentPermissionPolicy : IAgentPermissionPolicy, IAgentToolCallPermissionPolicy
{
    private readonly IAgentPermissionPolicy _basePolicy;
    private readonly HashSet<string> _toolNames;

    public ComputerUseAgentPermissionPolicy(IAgentPermissionPolicy basePolicy)
    {
        _basePolicy = basePolicy ?? throw new ArgumentNullException(nameof(basePolicy));
        _toolNames = new HashSet<string>(ComputerTools.AllToolNames, StringComparer.OrdinalIgnoreCase);
    }

    public AgentToolPermission GetPermission(string toolName)
    {
        if (!string.IsNullOrWhiteSpace(toolName) && _toolNames.Contains(toolName))
            return AgentToolPermission.RequireApproval;
        return _basePolicy.GetPermission(toolName);
    }

    public AgentToolPermission GetPermission(AgentToolDefinition tool, AgentToolCall call)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(call);
        if (_toolNames.Contains(tool.Name))
            return AgentToolPermission.RequireApproval;
        return _basePolicy is IAgentToolCallPermissionPolicy callPolicy
            ? callPolicy.GetPermission(tool, call)
            : _basePolicy.GetPermission(tool.Name);
    }
}
