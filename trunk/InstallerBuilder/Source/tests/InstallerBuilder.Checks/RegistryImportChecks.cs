using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InstallerBuilder.App.Models;
using InstallerBuilder.App.Services;
using InstallerBuilder.App.ViewModels;
using InstallerBuilder.App.Views;

internal static class RegistryImportChecks
{
    private const string Header = "Windows Registry Editor Version 5.00\n";
    private const string Section = "[HKEY_CURRENT_USER\\Software\\ImporterDemo]\n";
    private static string Hex(string value) => string.Join(',', Encoding.Unicode.GetBytes(value).Select(b => b.ToString("x2")));

    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        var text = Header + "; comment\n" + Section + "@=\"Привет\"\n" +
            "\"Escaped\\\"Name\"=\"C:\\\\Demo; Folder\\\\file.txt\" ; comment\n" +
            "\"Enabled\"=dword:ffffffff\n" +
            "\"Bytes\"=hex:00,ff,\\\n  2a,01\n" +
            $"\"Home\"=hex(2):{Hex("%LocalAppData%\\Demo\0")}\n" +
            $"\"Items\"=hex(7):{Hex("Первый\0Второй\0\0")}\n" +
            "[HKEY_LOCAL_MACHINE\\Software\\ImporterDemo]\n" +
            "\"Large\"=hex(b):ff,ff,ff,ff,ff,ff,ff,ff\n";
        var entries = RegistryImportService.Parse(text);
        check(entries.Count == 7 && entries[0].Setting.Name == "" && entries[0].Setting.Value == "Привет",
            "REG import preserves Unicode and the default value");
        check(entries[1].Setting.Name == "Escaped\"Name" && entries[1].Setting.Value == @"C:\Demo; Folder\file.txt",
            "REG import unescapes quotes and backslashes without treating quoted semicolons as comments");
        check(entries[2].Setting.Kind == "DWORD" && entries[2].Setting.Value == "4294967295",
            "REG import decodes unsigned DWORD from hexadecimal");
        check(entries[3].Setting.Kind == "BINARY" && entries[3].Setting.Value == "00FF2A01",
            "REG import joins multiline binary data without losing bytes");
        check(entries[4].Setting.Kind == "EXPAND_SZ" && entries[4].Setting.Value == @"%LocalAppData%\Demo",
            "REG import preserves unexpanded environment references");
        check(entries[5].Setting.Kind == "MULTI_SZ" && entries[5].Setting.Value == "Первый\nВторой",
            "REG import converts UTF16 MULTI_SZ to the existing JSON contract");
        check(entries[6].Setting.Hive == "HKLM" && entries[6].Setting.Kind == "QWORD" && entries[6].Setting.Value == "18446744073709551615",
            "REG import decodes unsigned little-endian QWORD");
        check(RegistryImportService.Parse(Header + Section + "\"N\"=hex(4):78,56,34,12")[0].Setting.Value == "305419896",
            "REG import decodes DWORD byte form using little endian");
        check(RegistryImportService.Parse(Header + Section + $"\"S\"=hex(1):{Hex("Текст\0")}")[0].Setting.Value == "Текст",
            "REG import supports hex encoded SZ");
        check(RegistryImportService.Parse(Header + Section + "@=\"\"\n\"B\"=hex:\n\"M\"=hex(7):00,00").All(e => e.Setting.Value.Length == 0),
            "REG import preserves empty string, binary and multi-string values");
        check(RegistryImportService.Parse(Header + "[hKcU\\Software\\Semi;Colon]\n\"A;B\"=\"C;D\"")[0].Setting.Key == @"Software\Semi;Colon",
            "REG import accepts abbreviated hives and semicolons inside key names");

        foreach (var (label, bad) in new (string, string)[]
        {
            ("missing header", Section + "@=\"v\""),
            ("value before section", Header + "@=\"v\""),
            ("unsupported hive", Header + "[HKEY_CLASSES_ROOT\\Demo]\n@=\"v\""),
            ("key deletion", Header + "[-HKEY_CURRENT_USER\\Software\\Demo]"),
            ("value deletion", Header + Section + "\"N\"=-"),
            ("unsupported type", Header + Section + "\"N\"=hex(0):01"),
            ("DWORD overflow", Header + Section + "\"N\"=dword:100000000"),
            ("QWORD length", Header + Section + "\"N\"=hex(b):01,02"),
            ("malformed binary", Header + Section + "\"N\"=hex:0,ff"),
            ("trailing binary comma", Header + Section + "\"N\"=hex:00,"),
            ("truncated continuation", Header + Section + "\"N\"=hex:00,\\\n"),
            ("unclosed string", Header + Section + "\"N\"=\"broken"),
            ("unknown escape", Header + Section + "\"N\"=\"a\\nb\""),
            ("string suffix", Header + Section + "\"N\"=\"v\"junk"),
            ("odd UTF16 bytes", Header + Section + "\"N\"=hex(2):41,00,00"),
            ("unterminated hex string", Header + Section + "\"N\"=hex(2):41,00"),
            ("embedded NUL", Header + Section + $"\"N\"=hex(1):{Hex("A\0B\0")}"),
            ("unrepresentable multi-string", Header + Section + $"\"N\"=hex(7):{Hex("A\nB\0\0")}"),
            ("interior empty multi-string", Header + Section + $"\"N\"=hex(7):{Hex("A\0\0B\0\0")}"),
            ("empty section", Header + Section),
            ("duplicate targets", Header + Section + "\"N\"=\"one\"\n[hKcU\\software\\importerdemo]\n\"n\"=\"two\""),
            ("duplicate default targets", Header + Section + "@=\"one\"\n\"\"=\"two\"")
        })
        {
            var rejected = false;
            try { RegistryImportService.Parse(bad); }
            catch (RegistryImportException ex) { rejected = ex.Message.Length > 0; }
            check(rejected, "REG import rejects " + label);
        }
        RegistryImportException? diagnostic = null;
        try { RegistryImportService.Parse(Header + Section + "\"Good\"=\"v\"\n\"Bad\"=hex:zz"); }
        catch (RegistryImportException ex) { diagnostic = ex; }
        check(diagnostic?.Line == 4 && diagnostic.Message.StartsWith("Строка 4:"), "REG import diagnoses the physical value line");
        var limitRejected = false;
        try { RegistryImportService.Parse(Header + Section + string.Join('\n', Enumerable.Range(0, RegistryImportService.MaximumEntries + 1).Select(i => $"\"N{i}\"=\"v\""))); }
        catch (RegistryImportException) { limitRejected = true; }
        check(limitRejected, "REG import enforces the entry count limit");
        limitRejected = false;
        try { RegistryImportService.Parse(new string(' ', RegistryImportService.MaximumFileBytes + 1)); }
        catch (RegistryImportException) { limitRejected = true; }
        check(limitRejected, "REG parser enforces the input text limit");
        var example = RegistryImportService.Load(Path.Combine(AppContext.BaseDirectory, "DemoAssets", "registry-import-demo.reg"));
        check(example.Count == 7 && example.Select(e => e.Setting.Kind).Distinct().Count() == 6,
            "Bundled REG example imports all six supported types");

        var work = Path.Combine(folder, "reg-import");
        Directory.CreateDirectory(work);
        try
        {
            var path = Path.Combine(work, "all-types.reg");
            foreach (var (name, encoding) in new (string, Encoding)[]
            {
                ("UTF8", new UTF8Encoding(false, true)), ("UTF8 BOM", new UTF8Encoding(true, true)),
                ("UTF16 LE", new UnicodeEncoding(false, true, true)), ("UTF16 BE", new UnicodeEncoding(true, true, true))
            })
            {
                File.WriteAllText(path, text, encoding);
                check(RegistryImportService.Load(path)[0].Setting.Value == "Привет", "REG import reads " + name);
            }
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var ansi = Encoding.GetEncoding((int)GetACP());
            File.WriteAllText(path, "; legacy\nREGEDIT4\n" + Section + "@=\"legacy\"", ansi);
            check(RegistryImportService.Load(path)[0].Setting.Value == "legacy", "REGEDIT4 uses the Windows ANSI code page even with leading comments");
            var legacyHex = string.Join(',', ansi.GetBytes("legacy\0").Select(b => b.ToString("x2")));
            check(RegistryImportService.Parse("REGEDIT4\n" + Section + "@=hex(2):" + legacyHex)[0].Setting.Value == "legacy",
                "REGEDIT4 hex strings use ANSI bytes");
            File.WriteAllBytes(path, [0xff, 0xfe, 0x41]);
            var rejected = false;
            try { RegistryImportService.Load(path); } catch (RegistryImportException) { rejected = true; }
            check(rejected, "REG import rejects malformed file encoding");
            using (var large = File.Create(path)) large.SetLength(RegistryImportService.MaximumFileBytes + 1L);
            rejected = false;
            try { RegistryImportService.Load(path); } catch (RegistryImportException) { rejected = true; }
            check(rejected, "REG import rejects oversized files before reading them");
            File.WriteAllText(path, text, new UnicodeEncoding(false, true, true));

            var dialogs = new FakeDialogs { RegistryFile = path, Save = Path.Combine(work, "project.json") };
            var vm = new MainViewModel(dialogs);
            vm.Registry.ImportCommand.Execute(null);
            check(vm.Document.Registry.Count == 7 && vm.Registry.Entries.Count == 7 && vm.IsDirty && vm.Registry.SelectedEntry?.Name == "",
                "REG import updates the shared document, visible collection, selection and dirty state");
            check(vm.Registry.Entries.All(e => e.ComponentId is null) && vm.Registry.ImportMessage.Contains("7"),
                "REG import assigns common actions and reports the imported count");
            vm.SaveProject();
            var serialized = new ProjectFileService().Serialize(vm.Document);
            vm.NewCommand.Execute(null); dialogs.Open = dialogs.Save; vm.OpenCommand.Execute(null);
            check(!vm.IsDirty && vm.Registry.Entries.Count == 7 && new ProjectFileService().Serialize(vm.Document) == serialized,
                "REG imported types survive saving and reopening JSON v1");
            var selection = vm.Registry.SelectedEntry;
            var errors = dialogs.Errors;
            vm.Registry.ImportCommand.Execute(null);
            check(dialogs.Errors == errors + 1 && !vm.IsDirty && vm.Registry.Entries.Count == 7 && ReferenceEquals(selection, vm.Registry.SelectedEntry),
                "REG duplicate import preserves the saved session and selection");
            File.WriteAllText(path, Header + Section + "\"Fresh\"=\"ok\"\n\"Broken\"=hex:gg");
            vm.Registry.ImportCommand.Execute(null);
            check(!vm.IsDirty && new ProjectFileService().Serialize(vm.Document) == serialized && vm.Registry.Entries.Count == 7 && vm.Registry.ImportMessage.Contains("Строка 4"),
                "REG late syntax error leaves no partial changes and reports its line");
            File.WriteAllText(path, Header + Section + "\"Fresh\"=\"ok\"\n\"Enabled\"=dword:1");
            vm.Registry.ImportCommand.Execute(null);
            check(!vm.IsDirty && new ProjectFileService().Serialize(vm.Document) == serialized && vm.Registry.Entries.Count == 7,
                "REG late conflict with existing project values also leaves no partial changes");
            dialogs.RegistryFile = null; errors = dialogs.Errors;
            vm.Registry.ImportCommand.Execute(null);
            check(dialogs.Errors == errors && !vm.IsDirty && ReferenceEquals(selection, vm.Registry.SelectedEntry),
                "REG cancelled file dialog preserves the saved project");
            dialogs.RegistryFile = Path.Combine(work, "missing.reg");
            vm.Registry.ImportCommand.Execute(null);
            check(!vm.IsDirty && new ProjectFileService().Serialize(vm.Document) == serialized, "REG missing file preserves the project");
            var changes = 0;
            File.WriteAllText(path, text);
            var standalone = new RegistryViewModel(new ProjectDocument(), () => changes++, new FakeDialogs { RegistryFile = path });
            standalone.ImportCommand.Execute(null);
            check(changes == 1 && standalone.Entries.Count == 7, "REG successful batch raises one document-change notification");
            var locked = new RegistryViewModel(new ProjectDocument(), () => { }, dialogs, () => false);
            check(!locked.ImportCommand.CanExecute(null), "REG import command is disabled while the workspace cannot be edited");
            await CheckViewAsync(path, check);
        }
        finally
        {
            foreach (var file in Directory.GetFiles(work)) File.Delete(file);
            Directory.Delete(work);
        }
    }

    private static async Task CheckViewAsync(string path, Action<bool, string> check)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var model = new RegistryViewModel(new ProjectDocument(), () => { }, new FakeDialogs { RegistryFile = path });
                var view = new RegistryView { DataContext = model };
                var button = (Button)view.FindName("ImportRegistryButton");
                view.Measure(new Size(522, 330)); view.Arrange(new Rect(0, 0, 522, 330)); view.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                check(button.IsEnabled && button.Command == model.ImportCommand && button.ActualWidth > 0,
                    "Actual registry XAML exposes the bound import button at compact size");
                button.Command.Execute(null);
                check(model.Entries.Count == 7 && ((DataGrid)view.FindName("RegistryEntries")).Items.Count == 7,
                    "Actual registry XAML shows imported rows immediately");
                view.Background = Brushes.White;
                view.Measure(new Size(900, 650)); view.Arrange(new Rect(0, 0, 900, 650)); view.UpdateLayout();
                var bitmap = new RenderTargetBitmap(900, 650, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(view);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create(Path.Combine(AppContext.BaseDirectory, "registry-import-preview.png"))) encoder.Save(output);
                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        await finished.Task;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();
}
