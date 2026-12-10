using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;
using InstallerBuilder.App.Views;

internal static class RegistryChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        bool Parses(string kind, string text, Func<object?, bool> expected) =>
            RegistryValueCodec.TryParse(kind, text, out var value, out var error) && error.Length == 0 && expected(value);
        check(Parses("DWORD", "4294967295", value => value is uint.MaxValue) &&
              Parses("DWORD", "0xFFFFFFFF", value => value is uint.MaxValue), "DWORD decimal and hex preserve full unsigned 32-bit value");
        check(Parses("QWORD", "18446744073709551615", value => value is ulong.MaxValue) &&
              Parses("QWORD", "0xffffffffffffffff", value => value is ulong.MaxValue), "QWORD preserves full unsigned 64-bit value");
        foreach (var (kind, text) in new[] { ("DWORD", "4294967296"), ("QWORD", "18446744073709551616"),
                     ("DWORD", "-1"), ("DWORD", "1.0"), ("DWORD", ""), ("QWORD", "0x"), ("DWORD", "0xGG") })
            check(!RegistryValueCodec.TryParse(kind, text, out _, out _), $"Invalid {kind} rejected: {text}");
        check(Parses("BINARY", "00 FF\n2a", value => value is byte[] bytes && bytes.SequenceEqual(new byte[] { 0, 255, 42 })) &&
              Parses("BINARY", "00FF2a", value => value is byte[] bytes && bytes.SequenceEqual(new byte[] { 0, 255, 42 })),
            "Binary accepts whitespace separated bytes and contiguous hex without changing order");
        check(new[] { "F", "F F", "00,FF", "0xFF", "GG" }.All(text => !RegistryValueCodec.TryParse("BINARY", text, out _, out _)),
            "Binary rejects incomplete bytes, commas, prefixes and non-hex digits");
        check(Parses("EXPAND_SZ", "%LocalAppData%\\Тест", value => Equals(value, "%LocalAppData%\\Тест")),
            "Expandable strings preserve variables and Unicode without local expansion");
        check(Parses("MULTI_SZ", "Первая\r\nВторая", value => value is string[] lines && lines.SequenceEqual(new[] { "Первая", "Вторая" })),
            "Multi-string CRLF becomes two ordered elements");
        check(Parses("SZ", "", value => Equals(value, "")) && Parses("BINARY", "", value => value is byte[] { Length: 0 }) &&
              Parses("MULTI_SZ", "", value => value is string[] { Length: 0 }), "Empty text has explicit string, binary and multi-string meanings");
        check(!RegistryValueCodec.TryParse("MULTI_SZ", "one\n\ntwo", out _, out _) &&
              !RegistryValueCodec.TryParse("MULTI_SZ", "one\n", out _, out _) &&
              !RegistryValueCodec.TryParse("SZ", "a\0b", out _, out _) &&
              !RegistryValueCodec.TryParse("UNKNOWN", "text", out _, out _) &&
              !RegistryValueCodec.TryParse("SZ", null, out _, out _), "Invalid multi-string, NUL, unknown type and null text are diagnosed");

        var document = new ProjectDocument();
        document.Components.Add(new() { Id = "core", Name = "Основной" });
        document.Components.Add(new() { Id = "docs", Name = "Документация" });
        var setting = new RegistrySetting { Key = @"Software\Demo", Name = "", Value = "Привет", ComponentId = "CORE" };
        document.Registry.Add(setting);
        check(RegistrySettingsValidation.Validate(document).Count == 0, "Default value and case-insensitive component reference are valid");
        document.Registry.Add(new() { Key = @"software\demo", Name = "", ComponentId = "docs" });
        check(RegistrySettingsValidation.Validate(document).Any(issue => issue.Code == "REGISTRY_DUPLICATE"),
            "Duplicate default parameter across components is rejected ignoring case");
        document.Registry[1].Hive = "HKLM";
        check(RegistrySettingsValidation.Validate(document).Count == 0, "Different hives are distinct registry targets");
        document.Registry.RemoveAt(1);
        foreach (var key in new[] { "", @"\Software\Demo", @"Software\\Demo", @"Software\Demo\", @"hKcU\Software\Demo", "HKEY_LOCAL_MACHINE", "Software/Demo", "Software\0Demo" })
        {
            setting.Key = key;
            check(RegistrySettingsValidation.Validate(document).Any(issue => issue.Code == "REGISTRY"), $"Malformed registry key diagnosed: {key.Replace('\0', '?')}");
        }
        setting.Key = @"Software\Demo";
        setting.ComponentId = "missing";
        check(RegistrySettingsValidation.Validate(document).Any(issue => issue.Code == "ACTION_COMPONENT" && issue.Section == "Реестр"),
            "Missing registry component is diagnosed in registry section");
        setting.ComponentId = null;
        setting.Kind = "DWORD"; setting.Value = "999999999999";
        check(new ProjectValidationService().Validate(document).Issues.Any(issue => issue.Code == "REGISTRY_VALUE"),
            "Build preflight includes registry value validation");
        setting.Kind = "SZ"; setting.Value = ""; setting.Name = "A\0B";
        check(RegistrySettingsValidation.Validate(document).Any(issue => issue.Code == "REGISTRY_NAME"), "NUL in registry value name is rejected");
        setting.Name = "";
        var cancelled = false;
        try { RegistrySettingsValidation.Validate(document, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "Registry validation respects cancellation");
        cancelled = false;
        try { RegistrySettingsValidation.Validate(new ProjectDocument(), new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "Empty registry validation also respects cancellation");
        setting.Key = null!; setting.Name = null!; setting.Value = null!;
        check(RegistrySettingsValidation.Validate(document).Select(issue => issue.Code).ToHashSet()
                .IsSupersetOf(new[] { "REGISTRY", "REGISTRY_NAME", "REGISTRY_VALUE" }),
            "Malformed nullable registry fields produce diagnostics without crashing");

        var dialogs = new FakeDialogs { Choice = UnsavedChoice.Discard, Save = Path.Combine(folder, "registry-session.json") };
        var vm = new MainViewModel(dialogs);
        vm.Components.AddComponentCommand.Execute(null);
        var component = vm.Components.SelectedComponent!;
        component.Name = "Документация";
        vm.SaveProject();
        check(!vm.IsDirty && vm.Registry.Entries.Count == 0 && !vm.Registry.RemoveCommand.CanExecute(null),
            "Registry editor starts empty and cannot remove without selection");
        vm.Registry.AddCommand.Execute(null);
        var editor = vm.Registry.SelectedEntry!;
        check(vm.IsDirty && vm.Document.Registry.Count == 1 && vm.Registry.ValidationMessage == "", "Adding registry entry updates shared document and dirty state");
        editor.Hive = "HKLM"; editor.Key = @"Software\Команда"; editor.Name = "";
        editor.Kind = "BINARY"; editor.Value = "00 FF 2A";
        vm.Registry.SelectedComponent = vm.Registry.ComponentChoices.Single(choice => choice.Id == component.Id);
        check(editor.ComponentId == component.Id && editor.NameLabel == "(по умолчанию)" && vm.Registry.ValidationMessage == "",
            "Registry fields and selected component update underlying session");
        vm.SaveProject();
        editor.Value = "FF";
        check(vm.IsDirty, "Editing registry value marks saved project dirty");
        editor.Value = "00 FF 2A";
        check(!vm.IsDirty, "Reverting registry value restores clean saved snapshot");
        component.Name = "Документы 2";
        check(vm.Registry.SelectedComponent?.Label == "Документы 2" && editor.ComponentId == component.Id,
            "Component rename refreshes registry choices while keeping stable ID");
        vm.Components.RemoveComponentCommand.Execute(null);
        check(vm.Document.Components.Count == 1, "Registry component binding protects referenced component from deletion");
        vm.SaveProject();
        var registrySnapshot = new ProjectFileService().Serialize(vm.Document);
        vm.NewCommand.Execute(null);
        check(vm.Registry.Entries.Count == 0 && vm.Registry.SelectedEntry is null, "New project replaces registry editor state");
        dialogs.Open = dialogs.Save; vm.OpenCommand.Execute(null);
        check(new ProjectFileService().Serialize(vm.Document) == registrySnapshot && !vm.IsDirty &&
              vm.Registry.SelectedEntry?.Value == "00 FF 2A" && vm.Registry.SelectedComponent?.Label == "Документы 2",
            "Reopening JSON restores all registry fields and component binding without dirtying project");
        vm.Registry.SelectedComponent = vm.Registry.ComponentChoices.Single(choice => choice.Id is null);
        vm.Components.RemoveComponentCommand.Execute(null);
        check(vm.Document.Components.Count == 0 && vm.Registry.SelectedEntry!.ComponentId is null,
            "Making registry action common allows removal of formerly referenced component");
        vm.Registry.RemoveCommand.Execute(null);
        check(vm.Document.Registry.Count == 0 && vm.Registry.SelectedEntry is null && !vm.Registry.RemoveCommand.CanExecute(null),
            "Removing final registry entry clears selection and shared JSON model");
        check(vm.Sections.Single(section => section.IsRegistry).IsPlaceholder == false, "Registry navigation selects implemented section");
        await CheckViewAsync(check);
    }

    private static async Task CheckViewAsync(Action<bool, string> check)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var errors = new BindingErrors();
            PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
            try
            {
                var doc = new ProjectDocument();
                doc.Components.Add(new() { Id = "core", Name = "Программа" });
                doc.Registry.Add(new() { Hive = "BAD", Key = @"Software\Test", Kind = "FUTURE", Value = "raw", ComponentId = "missing" });
                var files = new ProjectFileService();
                var original = files.Serialize(doc);
                var model = new RegistryViewModel(doc, () => { });
                var view = new RegistryView { DataContext = model };
                Layout(view);
                check(files.Serialize(doc) == original && model.SelectedComponent?.Id == "missing",
                    "Actual registry XAML preserves unsupported loaded values and dangling component until explicit edit");
                var grid = (DataGrid)view.FindName("RegistryEntries");
                check(grid.Items.Count == 1 && grid.IsReadOnly && !grid.CanUserDeleteRows && grid.ActualHeight >= 85,
                    "Actual registry XAML renders selectable list with space at compact window size");
                var valueBox = (TextBox)view.FindName("RegistryValue");
                valueBox.SetCurrentValue(TextBox.TextProperty, "Привет"); Layout(view);
                check(model.SelectedEntry?.Value == "Привет", "Actual registry value TextBox updates view model");
                var kindBox = (ComboBox)view.FindName("RegistryKind");
                kindBox.SetCurrentValue(ComboBox.TextProperty, "SZ"); Layout(view);
                var componentBox = (ComboBox)view.FindName("RegistryComponent");
                componentBox.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
                    model.ComponentChoices.Single(choice => choice.Id == "core")); Layout(view);
                check(model.SelectedEntry?.Kind == "SZ" && model.SelectedEntry.ComponentId == "core",
                    "Actual registry type and component controls bind edits");
                doc.Components[0].Name = "Переименован"; model.Refresh(); Layout(view);
                check(model.SelectedEntry?.ComponentId == "core" && model.SelectedComponent?.Label == "Переименован",
                    "Actual registry component selector survives options refresh without clearing binding");
                model.SelectedComponent = model.ComponentChoices.Single(choice => choice.Id is null); Layout(view);
                check(model.SelectedEntry?.ComponentId is null && componentBox.SelectedItem is RegistryComponentChoice { Id: null },
                    "Actual registry selector supports common action with null component ID");
                var first = model.SelectedEntry!;
                model.AddCommand.Execute(null); Layout(view);
                var second = model.SelectedEntry!;
                second.Value = "Вторая запись";
                model.SelectedEntry = first; Layout(view);
                check(valueBox.Text == "Привет" && first.Value == "Привет" && second.Value == "Вторая запись",
                    "Switching registry rows displays each value without overwriting another entry");
                var beforeSelection = files.Serialize(doc);
                model.SelectedEntry = second; Layout(view);
                model.SelectedEntry = first; Layout(view);
                check(files.Serialize(doc) == beforeSelection, "Registry row selection does not change JSON settings");
                model.SelectedEntry = second;
                model.RemoveCommand.Execute(null); Layout(view);
                model.RemoveCommand.Execute(null); Layout(view);
                check(grid.Items.Count == 0 && !valueBox.IsEnabled, "Registry detail editor disables after final row is removed");
                check(errors.Messages.Count == 0, "Registry XAML has no data-binding errors");
                completed.TrySetResult();
            }
            catch (Exception ex) { completed.TrySetException(ex); }
            finally { PresentationTraceSources.DataBindingSource.Listeners.Remove(errors); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
    private static void Layout(FrameworkElement view)
    {
        view.Measure(new Size(522, 330)); view.Arrange(new Rect(0, 0, 522, 330)); view.UpdateLayout();
        view.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }
    private sealed class BindingErrors : TraceListener
    {
        public List<string> Messages { get; } = [];
        public override void Write(string? message) { if (!string.IsNullOrEmpty(message)) Messages.Add(message); }
        public override void WriteLine(string? message) => Write(message);
    }
}
