using System.IO.Pipes;
using System.Security.Principal;
using Axiom.Contracts;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Axiom.WinUI;

public sealed partial class WorkbenchWindow
{
    private void BuildConfigurationBackup()
    {
        var body = Column(12);
        body.Children.Add(Text("手动导出", 17, Ink, true));
        body.Children.Add(Text("仅导出已保存的规则、工具配置、程序组、Steam 设置、游戏模式、快捷键和草稿。文件为明文，可能包含程序路径、启动参数和个人信息，请妥善保管。", 14, Muted));
        var export = Action("导出配置");
        export.Click += async (_, _) => await TransferConfigurationAsync(false);
        body.Children.Add(export);
        body.Children.Add(Text("从文件恢复", 17, Ink, true));
        body.Children.Add(Text("先预览差异。确认后将停止后台并整体替换配置，所有自动化先暂停，快捷键和工具先关闭。活动与观察记录、登录启动、分类和外观保留本机设置。", 14, Muted));
        var preview = Action("选择备份并预览");
        preview.Click += async (_, _) => await TransferConfigurationAsync(true);
        body.Children.Add(preview);
        content.Children.Add(Card(body));
    }

    private async Task TransferConfigurationAsync(bool restore)
    {
        if (busy || closed) return;
        SetBusy(true);
        var confirmed = false;
        try
        {
            byte[]? bytes = null;
            string? output = null;
            if (restore)
            {
                var picker = new FileOpenPicker(AppWindow.Id);
                picker.FileTypeFilter.Add(".json");
                var selection = await picker.PickSingleFileAsync();
                if (selection is null) return;
                using var file = File.OpenRead(selection.Path);
                if (file.Length is < 1 or > ConfigurationTransfer.MaximumBytes) throw new InvalidDataException("请选择 40 MiB 以内的配置备份。");
                bytes = new byte[(int)file.Length];
                await file.ReadExactlyAsync(bytes);
            }
            else
            {
                var picker = new FileSavePicker(AppWindow.Id) { SuggestedFileName = $"Axiom-{DateTime.Now:yyyy-MM-dd-HHmmss}" };
                picker.FileTypeChoices.Add("Axiom 配置", new List<string> { ".json" });
                var selection = await picker.PickSaveFileAsync();
                if (selection is null) return;
                output = selection.Path;
                if (!output.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFullPath(output).StartsWith(Path.TrimEndingDirectorySeparator(AxiomUserData.Root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("请将 JSON 备份保存在 Axiom 数据目录之外。");
            }
            var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new UnauthorizedAccessException();
            using var pipe = new NamedPipeClientStream(".", AutomationProtocol.PipeName(sid), PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await pipe.ConnectForUserAsync(3000, timeout.Token);
            var id = Guid.NewGuid().ToString("N");
            await AutomationProtocol.WriteAsync(pipe, new(1, restore ? "preview-configuration" : "export-configuration", id,
                DateTimeOffset.UtcNow.AddSeconds(15), Configuration: bytes is null ? null : new(bytes.Length)), timeout.Token);
            if (bytes is not null) await ConfigurationTransfer.WriteAsync(pipe, bytes, timeout.Token);
            async Task<AutomationMessage> Receive(string expected)
            {
                var result = await AutomationProtocol.ReadAsync(pipe, timeout.Token);
                if (result.Version != 1 || result.RequestId != id || result.Type != expected)
                    throw new InvalidDataException(result.Error ?? "后台未确认操作。");
                return result;
            }
            if (!restore)
            {
                var transfer = (await Receive("configuration")).Configuration ?? throw new InvalidDataException("未收到配置。");
                var data = await transfer.ReadAsync(pipe, timeout.Token);
                var temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, data, timeout.Token);
                    File.Move(temp, output!, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                ShowNotice("配置已导出到 " + output, true);
                return;
            }
            var preview = (await Receive("configuration-preview")).Configuration;
            if (preview?.Summary is null || preview.Confirmation is null) throw new InvalidDataException("未收到恢复预览。");
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var review = Column(10);
            if (GameModeDirty) review.Children.Add(Text("游戏模式还有未保存的更改。继续恢复将放弃这些更改。", 14, Amber, true));
            review.Children.Add(Text("请只恢复可信备份。确认后会停止后台并替换下列配置，当前配置中未包含在备份里的项目会被移除。所有任务将暂停，快捷键、游戏模式与同步工具将关闭。", 14, Ink));
            review.Children.Add(new ScrollViewer { MaxHeight = 260, Content = Text(preview.Summary, 13, Muted) });
            if (await ShowDialogAsync(new ContentDialog
            {
                Title = "预览配置变化", Content = review, PrimaryButtonText = "停止后台并替换", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close, XamlRoot = shell.XamlRoot
            }) != ContentDialogResult.Primary || closed) return;
            confirmed = true;
            timeout.CancelAfter(TimeSpan.FromSeconds(70));
            await AutomationProtocol.WriteAsync(pipe, new(1, "confirm-configuration", id,
                Configuration: new(0, Confirmation: preview.Confirmation)), timeout.Token);
            await Receive("configuration-restored");
            await ShowDialogAsync(new ContentDialog
            {
                Title = "配置已恢复", Content = "后台已停止。请重新打开 Axiom，检查规则及程序路径后按需启用。", CloseButtonText = "退出",
                XamlRoot = shell.XamlRoot
            });
            closingConfirmed = true; Close();
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            ShowNotice((confirmed ? "未确认恢复结果，请重新打开 Axiom 并核对配置。" : "操作未完成。") + error.Message);
        }
        finally { SetBusy(false); }
    }
}
