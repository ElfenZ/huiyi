using Avalonia;
using Avalonia.Controls;
using HuiYi.Localization;

namespace HuiYi.Mac;

/// Renames a voice in the library (the Windows app's VoiceRenameWindow). Saves only on 保存, keeps
/// the reason it can't by the field, and offers to merge into the voice that already has the name.
public sealed class VoiceRenameWindow : CardWindow<bool>
{
    private const string DuplicateQuestion = "已有同名声纹，合并为一人？";

    /// True when renamed or merged; false when cancelled.
    public static Task<bool> Ask(Window owner, VoiceLibrary voices, VoiceProfile profile) =>
        new VoiceRenameWindow(voices, profile).Ask(owner);

    public static Window ForSnapshot(VoiceLibrary voices, VoiceProfile profile) => new VoiceRenameWindow(voices, profile);

    /// Developer snapshot: the merge question as it would open over the dialog.
    public static Window MergeConfirmationForSnapshot() => Dialog.ForSnapshot(L.T("声纹改名"), L.T(DuplicateQuestion), L.T("合并"), false);

    private VoiceRenameWindow(VoiceLibrary voices, VoiceProfile profile)
    {
        UiText.Set(this, TitleProperty, () => L.T("声纹改名"));
        var body = new StackPanel { Width = 340 };
        body.Children.Add(Heading(() => L.T("声纹改名")));
        body.Children.Add(Label(() => L.T("名称"), 14));
        var name = new TextBox { Text = profile.Name };
        body.Children.Add(name);
        var error = new TextBlock
        {
            Foreground = Palette.Warn, FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false,
            Margin = new Thickness(0, 8, 0, 0),
        };
        body.Children.Add(error);
        name.TextChanged += (_, _) => error.IsVisible = false;
        body.Children.Add(Note(() => L.T("新会议识别此声纹时使用新名称，历史会议不变。"), 8));

        async Task Save()
        {
            var result = voices.RenameWithResult(profile.Id, name.Text ?? "", out var duplicateId);
            if (result == VoiceRenameResult.DuplicateName && duplicateId != null)
            {
                if (!await Dialog.Confirm(this, L.T("声纹改名"), L.T(DuplicateQuestion), L.T("合并")))
                {
                    name.Focus();
                    return;
                }
                result = voices.Merge(profile.Id, duplicateId) ? VoiceRenameResult.Saved : VoiceRenameResult.SaveFailed;
            }
            if (result == VoiceRenameResult.Saved)
            {
                Finish(true);
                return;
            }
            var message = result switch
            {
                VoiceRenameResult.EmptyName => "请输入声纹名称。",
                VoiceRenameResult.NotFound => "此声纹已不存在，请返回声纹库。",
                _ => "保存失败，请检查数据目录的写入权限后重试。",
            };
            UiText.Set(error, TextBlock.TextProperty, () => L.T(message));
            error.IsVisible = true;
            name.Focus();
        }
        var ok = Btn(() => L.T("保存"), "primary", () => _ = Save());
        ok.IsDefault = true;
        DefaultAction = () => _ = Save();
        body.Children.Add(Buttons(CancelButton(), ok));
        SetBody(body);
        Opened += (_, _) => { name.Focus(); name.SelectAll(); };
    }
}
