using System.Numerics;
using Engine.Common.Core.Systems;
using Hexa.NET.ImGui;
using Engine.Interception;
using Serilog.Core;
using Serilog.Events;

namespace Engine.Client.Core.LayerSystem;

/// <summary>The newest messages of the log in a window. Any thread may log.</summary>
[ExcludeFromInterception]
public sealed class LogWidget : ILogEventSink, IUiRenderLayer
{
    // The files have the rest; a client runs for a long time.
    private const i32 Capacity = 4096;

    private static readonly LogEventLevel[] Levels = Enum.GetValues<LogEventLevel>();

    private static readonly Vector4 White = Vector4.One;

    private readonly Lock _lock = new();
    private readonly Queue<Line> _lines = new(Capacity);
    private readonly bool[] _shown = [.. Levels.Select(level => level != LogEventLevel.Verbose)];

    /// <summary>The lines of the shown levels, taken anew when something changed.</summary>
    private readonly List<Line> _visible = [];

    private bool _changed;
    private bool _enabled = true;

    public ref bool Enabled => ref _enabled;

    public void Emit(LogEvent logEvent)
    {
        lock (_lock)
        {
            if (_lines.Count == Capacity) _lines.Dequeue();
            _lines.Enqueue(new Line(logEvent));
            _changed = true;
        }
    }

    public void Attach()
    {
    }

    public void Update(UpdateInfo info)
    {
    }

    public void Detach()
    {
    }

    public void RenderUi(UpdateInfo info)
    {
        if (ImGui.Begin("Log")) RenderLog();
        ImGui.End();
    }

    private void RenderLog()
    {
        if (ImGui.Button("Clear"))
        {
            lock (_lock)
            {
                _lines.Clear();
                _changed = true;
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Copy")) ImGui.SetClipboardText(string.Join(Environment.NewLine, _visible.Select(line => line.Full)));

        var filtered = false;
        for (var i = 0; i < Levels.Length; i++)
        {
            ImGui.SameLine();
            filtered |= ImGui.Checkbox(Levels[i].ToString(), ref _shown[i]);
        }

        lock (_lock)
        {
            if (_changed || filtered)
            {
                _visible.Clear();
                foreach (var line in _lines)
                    if (_shown[(i32)line.Level]) _visible.Add(line);
                _changed = false;
            }
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable |
                                      ImGuiTableFlags.Hideable | ImGuiTableFlags.ScrollY;
        if (!ImGui.BeginTable("log", 4, flags)) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Severity", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 91);
        ImGui.TableSetupColumn("Context", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.DefaultHide, 200);
        ImGui.TableSetupColumn("Message or Exception", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        var followsEnd = ImGui.GetScrollY() >= ImGui.GetScrollMaxY();
        var clipper = new ImGuiListClipper();
        clipper.Begin(_visible.Count);
        while (clipper.Step())
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++) RenderLine(_visible[i]);
        clipper.End();
        if (followsEnd) ImGui.SetScrollHereY(1);
        ImGui.EndTable();
    }

    private static void RenderLine(Line line)
    {
        ImGui.TableNextRow();
        if (line.Level == LogEventLevel.Fatal)
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, ImGui.GetColorU32(ColorOf(LogEventLevel.Error)));
        ImGui.PushStyleColor(ImGuiCol.Text, line.Level == LogEventLevel.Fatal ? White : ColorOf(line.Level));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(line.Level.ToString());
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(line.Time);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(line.Context);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(line.FirstLine);
        ImGui.PopStyleColor();
        if (!ImGui.IsItemHovered()) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 60);
        ImGui.TextUnformatted(line.Message);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private static Vector4 ColorOf(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose or LogEventLevel.Debug => new Vector4(0.7f, 1, 1, 1),
        LogEventLevel.Information => White,
        LogEventLevel.Warning => new Vector4(1, 1, 0, 1),
        _ => new Vector4(1, 0.2f, 0.2f, 1),
    };

    /// <summary>Its texts are made when they are first seen: most lines never are.</summary>
    private sealed class Line(LogEvent logEvent)
    {
        public LogEventLevel Level => logEvent.Level;
        public string Time => field ??= logEvent.Timestamp.ToString("HH:mm:ss.fff");

        public string Context => field ??= logEvent.Properties.GetValueOrDefault("SourceContext") is ScalarValue { Value: string name }
            ? name
            : "";

        public string Message => field ??= logEvent.Exception is { } exception
            ? $"{logEvent.RenderMessage()} : {exception}"
            : logEvent.RenderMessage();

        // Every row has to be equally high to draw only those in view.
        public string FirstLine => field ??= Message.Split('\n', 2)[0].TrimEnd('\r');

        public string Full => $"{Time} {Level} {Context} {Message}";
    }
}
