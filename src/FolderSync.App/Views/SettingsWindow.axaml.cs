using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using FolderSync.App.Services;
using FolderSync.App.ViewModels;
using FolderSync.Core;

namespace FolderSync.App.Views;

public partial class SettingsWindow : Window
{
    private SettingsViewModel Vm => (SettingsViewModel)DataContext!;

    public SettingsWindow()
    {
        InitializeComponent();
    }

    public async void BtnClearBaseline_Click(object? sender, RoutedEventArgs e)
    {
        var total = BaselineStore.CountAllEntries();
        if (total == 0)
        {
            await E2eSilent.Info(this, "当前没有可清理的基线索引。", "清理基线索引");
            return;
        }
        if (!await E2eSilent.Confirm(this,
            $"确定清理全部任务的块级增量基线索引？\n共 {total} 条（约 {Executor.FormatSize(total * 88L)} 索引量）。\n（不影响两侧文件内容；下次同步大文件时自动重建）",
            "清理基线索引")) return;
        await Vm.ClearBaselineAsync(() => Task.FromResult(true));
        await E2eSilent.Info(this, "基线索引已清理。", "清理基线索引");
    }

    public void Close_Click(object? sender, RoutedEventArgs e) => Close();

    public async void BtnResetLayout_Click(object? sender, RoutedEventArgs e)
    {
        if (Owner is MainWindow main)
            main.ResetWindowLayout();   // 清记录 + 立即回默认尺寸/居中/默认列宽
        else
            AppSettings.ClearWindowLayout();
        await E2eSilent.Info(this, "已还原窗口位置、大小和列宽为默认布局。", "还原窗口布局");
    }

    /// <summary>「数据存放位置」改动：确认后登记请求并重启搬迁；取消或被阻止时下拉框退回当前位置。</summary>
    public async void DataLocation_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo || e.AddedItems.Count == 0) return;
        var target = (Core.Platform.DataStore.Location)Math.Clamp(combo.SelectedIndex, 0, 1);
        if (target == DataLocationService.Current) return;
        var blocked = DataLocationService.BlockReason(target);
        if (blocked == null)
        {
            var note = target == Core.Platform.DataStore.Location.Portable
                ? "\n\n数据随程序文件夹走：移动或删除程序目录会一并带走数据。" : "";
            var ok = await E2eSilent.Confirm(this,
                $"把全部数据（任务、版本库、日志、设置，共 {Vm.DataSizeText}）移到：\n{DataLocationService.PathOf(target)}" +
                $"\n\n程序会自动重启完成搬迁。继续？{note}",
                "切换数据存放位置");
            if (ok)
            {
                try { DataLocationService.RestartTo(target); }
                catch (Exception ex) { blocked = "切换没有开始：" + ex.Message; }
            }
        }
        if (blocked != null)
            await E2eSilent.Alert(this, blocked, "数据存放位置");
        combo.SelectedIndex = (int)DataLocationService.Current;   // 未切换成功：退回
    }
}
