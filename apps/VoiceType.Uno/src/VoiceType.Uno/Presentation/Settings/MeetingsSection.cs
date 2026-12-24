using VoiceType.Uno.Localization;
using VoiceType.Uno.Meetings;
using VoiceType.Uno.Presentation.History;
using VoiceType.Uno.Services.Meetings;

namespace VoiceType.Uno.Presentation.SettingsUi;

/// <summary>
/// Meetings: offer (or start) a recording when a program starts a call, what happens with the beginning and the end of the call,
/// the tray and autostart, and the choice per program. Desktop heads only. Everything applies at once; recording without asking
/// is confirmed first.
/// </summary>
internal sealed class MeetingsSection : SettingsSectionView
{
    public MeetingsSection(SettingsContext context) : base(context)
    {
    }

    protected override UIElement Build()
    {
        var live = Ctx.Live.Meetings;
        var stack = new StackPanel();
        if (!MeetingHost.IsSupported)
        {
            stack.Children.Add(SettingsRows.Note(Loc.T("Meetings.Settings.Unsupported")));
            return stack;
        }

        stack.Children.Add(SettingsRows.Card(
            Toggle(Symbol.Phone, "Meetings.Settings.Enable", "Meetings.Settings.Enable.Detail", live.Enabled, (s, on) => s.Enabled = on)));

        var mode = Choice(
            [Loc.T("Meetings.Settings.Mode.Offer"), Loc.T("Meetings.Settings.Mode.Auto")],
            string.Equals(live.Mode, nameof(MeetingMode.Auto), StringComparison.OrdinalIgnoreCase) ? 1 : 0,
            Loc.T("Meetings.Settings.Mode"), auto: 1,
            index => Change(s => s.Mode = (index == 1 ? MeetingMode.Auto : MeetingMode.Offer).ToString()));
        stack.Children.Add(SettingsRows.Card(
            SettingsRows.Row(SettingsRows.Icon(Symbol.Microphone), Loc.T("Meetings.Settings.Mode"), null, mode),
            Toggle(Symbol.Previous, "Meetings.Settings.KeepBeginning", "Meetings.Settings.KeepBeginning.Detail", live.KeepBeginning, (s, on) => s.KeepBeginning = on),
            Toggle(Symbol.Stop, "Meetings.Settings.StopWhenEnded", null, live.StopWhenEnded, (s, on) => s.StopWhenEnded = on)));

        // macOS has no tray icon and no autostart entry here.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            stack.Children.Add(SettingsRows.Card(
                Toggle(Symbol.HideBcc, "Meetings.Settings.Background", null, live.StayInTray, (s, on) => s.StayInTray = on),
                Toggle(Symbol.Play, "Meetings.Settings.Autostart", null, live.StartWithSystem, (s, on) => s.StartWithSystem = on)));
        }

        stack.Children.Add(SettingsRows.SectionHeader(Loc.T("Meetings.Settings.Programs")));
        stack.Children.Add(SettingsRows.Card(MeetingCatalog.All.Select(ProgramRow).ToArray<UIElement>()));
        return stack;
    }

    private UIElement ProgramRow(MeetingProgram program)
    {
        // A program that is off unless chosen has no "As above".
        MeetingMode?[] choices = program.DefaultOff
            ? [MeetingMode.Off, MeetingMode.Offer, MeetingMode.Auto]
            : [null, MeetingMode.Off, MeetingMode.Offer, MeetingMode.Auto];
        var own = Ctx.Live.Meetings.Override(program.Key) ?? (program.DefaultOff ? MeetingMode.Off : null);
        var combo = Choice(
            choices.Select(Title).ToArray(), Array.IndexOf(choices, own), program.Name, Array.IndexOf(choices, MeetingMode.Auto),
            index => Change(s =>
            {
                if (choices[index] is not { } chosen || (program.DefaultOff && chosen == MeetingMode.Off))
                    s.Programs.Remove(program.Key);
                else
                    s.Programs[program.Key] = chosen.ToString();
            }));
        return SettingsRows.Row(SettingsRows.Icon(Symbol.Contact), program.Name, null, combo);
    }

    private static string Title(MeetingMode? mode) => mode switch
    {
        MeetingMode.Off => Loc.T("Meetings.Settings.Program.Off"),
        MeetingMode.Offer => Loc.T("Meetings.Settings.Mode.Offer"),
        MeetingMode.Auto => Loc.T("Meetings.Settings.Mode.Auto"),
        _ => Loc.T("Meetings.Settings.Program.Default"),
    };

    private Grid Toggle(Symbol icon, string title, string? detail, bool isOn, Action<MeetingSettings, bool> set) =>
        SettingsRows.Row(SettingsRows.Icon(icon), Loc.T(title), detail is null ? null : Loc.T(detail),
            SettingsRows.Switch(isOn, Loc.T(title), on => Change(s => set(s, on))));

    /// <summary>A combo box where choosing "record without asking" (index <paramref name="auto"/>) asks first.</summary>
    private ComboBox Choice(IReadOnlyList<string> items, int selected, string name, int auto, Action<int> apply)
    {
        ComboBox? combo = null;
        var current = selected;
        combo = SettingsRows.Combo(items, selected, name, index => _ = ChooseAsync(index), minWidth: 180);
        return combo;

        async Task ChooseAsync(int index)
        {
            if (index == current)
                return;
            if (index == auto && !await HistoryDialogs.AskAsync(Ctx.XamlRoot, Loc.T("Meetings.Settings.Mode.Auto"),
                    Loc.T("Meetings.Settings.Auto.Confirm"), Loc.T("Meetings.Settings.Mode.Auto")))
            {
                combo.SelectedIndex = current;
                return;
            }
            current = index;
            apply(index);
        }
    }

    private void Change(Action<MeetingSettings> change) => Ctx.Change(s => change(s.Meetings));
}
