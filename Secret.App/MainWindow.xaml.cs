using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Secret.Core;
using Secret.Windows;

namespace Secret.App;

public partial class MainWindow : Window
{
    private enum GateMode { Start, Unlock, Create, Open, Restore, RestoreCommit, Register }
    private readonly VaultService vaults;
    private readonly WindowsVaultPlatform platform;
    private readonly WorkspaceView deskView = new();
    private readonly DispatcherTimer autosave;
    private VaultSession? session;
    private VaultSession? candidate;
    private PreparedRestore? prepared;
    private string? currentPath;
    private GateMode gateMode;
    private CancellationTokenSource? gateCancel;
    private Task? gateWork;
    private Task? deskLeave;
    private bool closingWindow;
    private bool mayClose;
    private int uiEpoch;
    private Guid folderId;
    private bool rebuilding;
    private Catalog? catalog;
    private Entry? picked;
    private GridLength expandedFolderWidth = new(164);

    public MainWindow(VaultService vaults, WindowsVaultPlatform platform)
    {
        this.vaults = vaults;
        this.platform = platform;
        InitializeComponent();
        DataContext = deskView;
        autosave = new DispatcherTimer(TimeSpan.FromMilliseconds(525), DispatcherPriority.Background, SaveTick, Dispatcher);
        autosave.Stop();
        searchDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, ExecuteSearch, Dispatcher);
        searchDelay.Stop();
        currentPath = platform.LoadWorkspace();
        PresentGate(currentPath is null ? GateMode.Start : GateMode.Unlock);
    }

    private void PresentGate(GateMode mode, string? message = null, bool isError = true)
    {
        gateMode = mode;
        Gate.Visibility = Visibility.Visible;
        Desk.Visibility = Visibility.Collapsed;
        LockShield.Visibility = Visibility.Collapsed;
        SetGateFeedback(message, isError);
        GateProgress.Visibility = Visibility.Collapsed;
        PasswordInput.Clear();
        ConfirmationInput.Clear();
        GateFields.IsEnabled = true;
        GateNavigation.IsEnabled = true;
        GateNavigation.Visibility = mode is GateMode.Start or GateMode.Unlock ? Visibility.Visible : Visibility.Collapsed;
        GateCreateButton.Style = (Style)FindResource(mode == GateMode.Start ? "Primary" : "QuietButton");
        GateWorkspaceCard.Visibility = mode == GateMode.Unlock ? Visibility.Visible : Visibility.Collapsed;
        GateWorkspaceName.Text = mode == GateMode.Unlock ? ShortPathLabel(currentPath ?? "") : "";
        GateWorkspacePath.Text = mode == GateMode.Unlock ? currentPath ?? "" : "";
        GateWorkspaceCard.ToolTip = currentPath;
        ConfirmGate.IsEnabled = true;
        PasswordField.Visibility = mode is GateMode.Start or GateMode.Register or GateMode.RestoreCommit
            ? Visibility.Collapsed : Visibility.Visible;
        ConfirmationField.Visibility = mode == GateMode.Create ? Visibility.Visible : Visibility.Collapsed;
        PathField.Visibility = mode is GateMode.Open or GateMode.Create or GateMode.Restore
            ? Visibility.Visible : Visibility.Collapsed;
        BackupField.Visibility = mode == GateMode.Restore ? Visibility.Visible : Visibility.Collapsed;
        CancelGate.Visibility = mode is GateMode.Create or GateMode.Open or GateMode.Restore or GateMode.RestoreCommit or GateMode.Register
            ? Visibility.Visible : Visibility.Collapsed;
        CancelGate.Content = "返回";
        ConfirmGate.Visibility = mode == GateMode.Start ? Visibility.Collapsed : Visibility.Visible;
        PathLabel.Content = mode == GateMode.Restore ? "恢复目录" : "工作区目录";
        (GateTitle.Text, GateHint.Text, ConfirmGate.Content) = mode switch
        {
            GateMode.Start => ("开始使用 Secret", "工作区用于保存加密的备忘录、图片和文件。", "打开"),
            GateMode.Unlock => ("解锁工作区", "输入主密码，继续访问这个工作区。", "解锁"),
            GateMode.Create => ("新建工作区", "选择新目录或空目录，并设置主密码。", "创建工作区"),
            GateMode.Open => ("打开已有工作区", "选择 Secret 工作区目录，并输入它的主密码。", "打开"),
            GateMode.Restore => ("从备份恢复", "选择加密备份和一个新目录或空目录。", "恢复工作区"),
            GateMode.RestoreCommit => ("恢复工作区", "备份已通过验证。目标目录可用后，可以继续恢复。", "重试发布"),
            _ => ("登记当前工作区", "工作区已准备好。登记当前位置后，下次打开 Secret 可直接解锁。", "重试登记")
        };
        if (mode == GateMode.Unlock) Dispatcher.BeginInvoke(() => PasswordInput.Focus(), DispatcherPriority.Input);
    }

    private void SetGateFeedback(string? message, bool isError = false)
    {
        GateMessage.Text = message ?? "";
        GateMessage.Foreground = (Brush)FindResource(isError ? "Error" : "Ink");
        GateFeedback.Tag = isError ? "Error" : null;
        GateFeedback.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void GatePathChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox input) input.Tag = ShortPathLabel(input.Text);
    }

    private static string ShortPathLabel(string path)
    {
        string leaf = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return leaf.Length == 0 ? path : leaf;
    }

    private async void ChooseCreate(object sender, RoutedEventArgs e) => await ChangeGate(GateMode.Create);
    private async void ChooseOpen(object sender, RoutedEventArgs e) => await ChangeGate(GateMode.Open);
    private async void ChooseRestore(object sender, RoutedEventArgs e) => await ChangeGate(GateMode.Restore);

    private async Task ChangeGate(GateMode mode)
    {
        if (gateWork is not null || closingWindow) return;
        if (prepared is not null)
        {
            var old = prepared;
            prepared = null;
            await Task.Run(old.Dispose);
        }
        if (candidate is not null)
        {
            var old = candidate;
            candidate = null;
            await old.DisposeAsync();
        }
        PathInput.Clear();
        BackupInput.Clear();
        PresentGate(mode);
    }

    private void BrowseDirectory(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = gateMode == GateMode.Restore ? "选择恢复目录" : "选择工作区目录" };
        if (dialog.ShowDialog(this) == true) PathInput.Text = dialog.FolderName;
    }

    private void BrowseBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择 Secret 备份", Filter = "Secret 加密备份|*.secretbackup", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) BackupInput.Text = dialog.FileName;
    }

    private async void CancelGateOperation(object sender, RoutedEventArgs e)
    {
        if (gateWork is not null)
        {
            gateCancel?.Cancel();
            return;
        }
        await ChangeGate(currentPath is null ? GateMode.Start : GateMode.Unlock);
    }

    private static unsafe byte[] PasswordBytes(PasswordBox box)
    {
        using var password = box.SecurePassword;
        IntPtr address = Marshal.SecureStringToGlobalAllocUnicode(password);
        try
        {
            ReadOnlySpan<char> chars = new(address.ToPointer(), password.Length);
            var data = new byte[Encoding.UTF8.GetByteCount(chars)];
            Encoding.UTF8.GetBytes(chars, data);
            return data;
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(address);
            box.Clear();
        }
    }

    private async void SubmitGate(object sender, RoutedEventArgs e)
    {
        if (gateWork is not null || closingWindow) return;
        gateCancel = new CancellationTokenSource();
        Task work = ExecuteGate(gateCancel.Token);
        gateWork = work;
        try { await work; }
        finally
        {
            gateWork = null;
            gateCancel.Dispose();
            gateCancel = null;
        }
    }

    private async Task ExecuteGate(CancellationToken token)
    {
        GateFields.IsEnabled = false;
        GateNavigation.IsEnabled = false;
        ConfirmGate.IsEnabled = false;
        CancelGate.Visibility = Visibility.Visible;
        CancelGate.Content = "取消";
        GateProgress.Visibility = Visibility.Visible;
        GateProgress.IsIndeterminate = true;
        SetGateFeedback(gateMode == GateMode.Restore ? "正在验证备份…" : "处理中…");
        GateMode mode = gateMode;
        byte[]? password = null;
        byte[]? confirmation = null;
        try
        {
            if (mode is GateMode.Create or GateMode.Open or GateMode.Restore or GateMode.Unlock)
            {
                string? directory = mode == GateMode.Unlock ? currentPath : PathInput.Text.Trim();
                if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("请选择工作区目录。");
                password = PasswordBytes(PasswordInput);
                if (password.Length == 0) throw new ArgumentException("请输入主密码。");
                if (mode == GateMode.Create)
                {
                    confirmation = PasswordBytes(ConfirmationInput);
                    if (!CryptographicOperations.FixedTimeEquals(password, confirmation))
                        throw new ArgumentException("两次输入的主密码不一致。");
                    candidate = await Task.Run(() => vaults.Create(directory, password, token));
                }
                else if (mode == GateMode.Restore)
                {
                    string filename = BackupInput.Text.Trim();
                    if (filename.Length == 0) throw new ArgumentException("请选择备份文件。");
                    var restoreProgress = new Progress<TransferProgress>(p =>
                    {
                        if (gateMode == GateMode.Restore && GateProgress.Visibility == Visibility.Visible)
                        {
                            GateProgress.IsIndeterminate = p.Total <= 0;
                            if (p.Total > 0) GateProgress.Value = 100d * p.Completed / p.Total;
                            SetGateFeedback(p.Total > 0 ? $"{p.Detail}  {p.Completed}/{p.Total}" : p.Detail);
                        }
                    });
                    prepared = await Task.Run(() => vaults.PrepareRestore(filename, directory, password, token, restoreProgress));
                }
                else candidate = await Task.Run(() => vaults.Open(directory, password, token));
            }
            if (prepared is not null)
            {
                var ready = prepared;
                candidate = await Task.Run(() => ready.Publish(token));
                prepared = null;
                ready.Dispose();
            }
            if (candidate is not null)
            {
                var unlocked = candidate;
                await Task.Run(() => platform.RememberWorkspace(unlocked.Root));
                currentPath = unlocked.Root;
                if (closingWindow)
                {
                    candidate = null;
                    await unlocked.DisposeAsync();
                    return;
                }
                candidate = null;
                EnterDesk(unlocked);
            }
        }
        catch (OperationCanceledException)
        {
            prepared?.Dispose();
            prepared = null;
            PresentGate(candidate is not null ? GateMode.Register : mode, "操作已取消。", isError: false);
        }
        catch (Exception ex)
        {
            if (candidate is not null) PresentGate(GateMode.Register, ex.Message);
            else if (prepared is not null) PresentGate(GateMode.RestoreCommit, ex.Message);
            else
            {
                SetGateFeedback(ex.Message, isError: true);
                if (PasswordField.Visibility == Visibility.Visible) _ = Dispatcher.BeginInvoke(() => PasswordInput.Focus(), DispatcherPriority.Input);
            }
        }
        finally
        {
            if (password is not null) CryptographicOperations.ZeroMemory(password);
            if (confirmation is not null) CryptographicOperations.ZeroMemory(confirmation);
            PasswordInput.Clear();
            ConfirmationInput.Clear();
            GateFields.IsEnabled = true;
            GateNavigation.IsEnabled = true;
            ConfirmGate.IsEnabled = true;
            GateProgress.Visibility = Visibility.Collapsed;
            CancelGate.Content = "返回";
            if (gateMode is GateMode.Start or GateMode.Unlock) CancelGate.Visibility = Visibility.Collapsed;
        }
    }

    private void EnterDesk(VaultSession opened)
    {
        uiEpoch++;
        session = opened;
        catalog = opened.ReadIndex();
        folderId = catalog.RootId;
        string vaultName = Path.GetFileName(opened.Root.TrimEnd(Path.DirectorySeparatorChar));
        VaultName.Text = vaultName;
        VaultLabel.Visibility = string.IsNullOrEmpty(vaultName) || string.Equals(vaultName, Title, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Collapsed : Visibility.Visible;
        VaultName.ToolTip = opened.Root;
        PasswordInput.Clear();
        ConfirmationInput.Clear();
        Desk.Visibility = Visibility.Visible;
        Gate.Visibility = Visibility.Collapsed;
        LockShield.Visibility = Visibility.Collapsed;
        DeskStatus.Text = "已解锁";
        ImportButton.IsEnabled = BackupButton.IsEnabled = ExportButton.IsEnabled = true;
        TransferProgress.Visibility = CancelTransfer.Visibility = SaveAlert.Visibility = Visibility.Collapsed;
        SaveErrorDetail.Text = "";
        RefreshWorkspace(rebuildFolders: true);
    }

    private void ToggleFolderPane(object sender, RoutedEventArgs e)
    {
        bool show = FolderPane.Visibility != Visibility.Visible;
        if (!show) expandedFolderWidth = FolderColumn.Width;
        FolderColumn.MinWidth = show ? 128 : 0;
        FolderColumn.Width = show ? expandedFolderWidth : new GridLength(0);
        FolderDividerColumn.Width = new GridLength(show ? 6 : 0);
        FolderPane.Visibility = FolderDivider.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        string label = show ? "收起目录侧栏" : "展开目录侧栏";
        ToggleFoldersButton.ToolTip = label;
        AutomationProperties.SetName(ToggleFoldersButton, label);
    }

    private async void LockWorkspace(object sender, RoutedEventArgs e)
    {
        if (deskLeave is not null || closingWindow) return;
        deskLeave = LeaveDesk(exiting: false);
        try { await deskLeave; }
        finally { deskLeave = null; }
    }

    private async Task LeaveDesk(bool exiting, bool discardConfirmed = false)
    {
        var opened = session;
        if (opened is null) return;
        LockPhaseLabel.Text = exiting ? "正在关闭工作区" : "正在锁定工作区";
        LockShield.Visibility = Visibility.Visible;
        Desk.Visibility = Visibility.Collapsed;
        uiEpoch++;
        session = null;
        autosave.Stop();
        transferCancellation?.Cancel();
        Task<LockResult> work = opened.LockAsync();
        ClearSelection();
        FolderTree.Items.Clear();
        deskView.Clear();
        organizing = false;
        ResetWorkspaceDrag();
        HideSearch(forgetQuery: true);
        SetTrashView(false);
        VaultName.Text = "";
        VaultName.ToolTip = null;
        catalog = null;
        LockResult result = await work;
        try { await Task.WhenAll(previewWorkers.ToArray()); }
        catch (Exception) { /* Obsolete preview results have already been cleared. */ }
        transferCancellation = null;
        string message = result.UnsavedNotes == 0 ? "" :
            $"有 {result.UnsavedNotes} 篇备忘录的最新修改未能保存。再次解锁将打开已保存的版本。";
        if (result.Error is not null && result.UnsavedNotes == 0) message = result.Error;
        if ((exiting || closingWindow) && message.Length > 0 && !(discardConfirmed && result.UnsavedNotes > 0))
            MessageBox.Show(this, message, "保存状态", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (!exiting && !closingWindow) PresentGate(GateMode.Unlock, message);
    }

    private async void ClosingWindow(object? sender, CancelEventArgs e)
    {
        if (mayClose) return;
        e.Cancel = true;
        if (closingWindow) return;
        closingWindow = true;
        var pending = deskLeave is null ? session : null;
        if (pending is not null)
        {
            autosave.Stop();
            transferCancellation?.Cancel();
            LockPhaseLabel.Text = "正在保存并关闭…";
            LockShield.Visibility = Visibility.Visible;
            Desk.Visibility = Visibility.Collapsed;
        }
        await Dispatcher.Yield(DispatcherPriority.Background);
        bool discardConfirmed = false;
        if (pending?.HasUnsaved == true)
        {
            string? failure = null;
            try { await pending.SaveAsync(); }
            catch (Exception ex) { if (pending.HasUnsaved) failure = ex.Message; }
            if (failure is not null)
            {
                var detail = new TextBlock { Text = "返回编辑可以保留草稿并重试保存。继续退出将放弃仍未保存的修改。", TextWrapping = TextWrapping.Wrap };
                var (dialog, _) = PromptWindow("关闭工作区", "备忘录还有修改未能保存", detail, 420, 214,
                    "仍然退出", destructive: true, cancelLabel: "返回编辑");
                discardConfirmed = dialog.ShowDialog() == true;
                if (!discardConfirmed)
                {
                    closingWindow = false;
                    LockShield.Visibility = Visibility.Collapsed;
                    Desk.Visibility = Visibility.Visible;
                    ShowSaveFailure(failure);
                    RetrySave.Focus();
                    return;
                }
            }
        }
        gateCancel?.Cancel();
        if (gateWork is not null) await gateWork;
        if (candidate is not null) await candidate.DisposeAsync();
        prepared?.Dispose();
        if (deskLeave is not null) await deskLeave;
        else await LeaveDesk(exiting: true, discardConfirmed);
        _ = Dispatcher.BeginInvoke(() =>
        {
            mayClose = true;
            Close();
        }, DispatcherPriority.Background);
    }
}
