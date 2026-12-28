using VrcTranslator;

namespace VrcTranslator.Desktop;

internal sealed class SpeechVoiceEditor : Form
{
    private readonly TextBox id = new() { AccessibleName = "音色 ID" };
    private readonly TextBox alias = new() { AccessibleName = "音色别名" };
    private readonly (SpeechVoiceLanguages Flag, CheckBox Box)[] languageBoxes;

    public SpeechVoiceEditor(Font font, SpeechVoiceChoice? existing, Func<string, bool> isDuplicate)
    {
        bool editing = existing is not null;
        Font = font;
        Text = editing ? "修改音色" : "添加音色";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(590, 326);
        Padding = new Padding(16, 10, 16, 12);
        DoubleBuffered = true;

        id.Text = existing?.Id ?? "";
        alias.Text = existing?.Alias ?? "";
        var languages = existing?.Languages ?? SpeechVoiceLanguages.All;

        var layout = new SettingsPage(558) { Dock = DockStyle.Fill };
        layout.Place(Label("音色 ID"), 0, 4, 96, 30);
        layout.Place(new TextFrame(id), 96, 4, 462, 30);
        layout.Place(Label("别名"), 0, 42, 96, 30);
        layout.Place(new TextFrame(alias), 96, 42, 462, 30);

        layout.Place(Label("支持的语言"), 0, 82, 96, 28);
        var selectAll = new SettingsButton("全选（16 种 / 复刻音色）", SettingsButtonStyle.Outline);
        var clearAll = new SettingsButton("清空");
        layout.Place(selectAll, 96, 82, 188, 26);
        layout.Place(clearAll, 294, 82, 66, 26);

        languageBoxes = SpeechLanguages.All.Select(info => (info.Flag, new CheckBox
        {
            Text = info.Name,
            Checked = languages.HasFlag(info.Flag)
        })).ToArray();
        for (int i = 0; i < languageBoxes.Length; i++)
        {
            int col = i % 4;
            int row = i / 4;
            layout.Place(languageBoxes[i].Box, 96 + col * 116, 118 + row * 30, 112, 26);
        }

        selectAll.Click += (_, _) =>
        {
            foreach (var (_, box) in languageBoxes) box.Checked = true;
        };
        clearAll.Click += (_, _) =>
        {
            foreach (var (_, box) in languageBoxes) box.Checked = false;
        };

        var hint = Label("音色复刻音色默认勾选全部 16 种语言；可按实际测试效果调整。", LabelTone.Muted);
        layout.Place(hint, 0, 240, 558, 22);

        var cancel = new SettingsButton("取消") { DialogResult = DialogResult.Cancel };
        var confirm = new SettingsButton("确定", SettingsButtonStyle.Primary);
        confirm.Click += (_, _) =>
        {
            if (VoiceId.Length == 0 || VoiceId.Any(char.IsControl))
            {
                MessageBox.Show(this, "请输入有效的音色 ID。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                id.Focus();
                return;
            }
            if (Alias.Any(char.IsControl))
            {
                MessageBox.Show(this, "别名不能包含控制字符。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                alias.Focus();
                return;
            }
            if (isDuplicate(VoiceId))
            {
                MessageBox.Show(this, "音色库中已有这个 ID。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                id.Focus();
                return;
            }

            var selectedLanguages = SpeechVoiceLanguages.None;
            foreach (var (flag, box) in languageBoxes)
                if (box.Checked) selectedLanguages |= flag;
            if (selectedLanguages == SpeechVoiceLanguages.None)
            {
                MessageBox.Show(this, "请勾选至少一种支持的语言。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                languageBoxes[0].Box.Focus();
                return;
            }
            Choice = new(VoiceId, Alias, selectedLanguages);
            DialogResult = DialogResult.OK;
        };
        layout.Place(cancel, 368, 268, 88, 31);
        layout.Place(confirm, 470, 268, 88, 31);
        Controls.Add(layout);
        CancelButton = cancel;
        AcceptButton = confirm;
        Shown += (_, _) => (editing ? alias : id).Focus();
        ApplyTheme();
    }

    public SpeechVoiceChoice? Choice { get; private set; }
    private string VoiceId => id.Text.Trim();
    private string Alias => alias.Text.Trim();

    public void ApplyTheme()
    {
        BackColor = UiTheme.Canvas;
        ForeColor = UiTheme.Ink;
        UiTheme.ApplyToChildren(this);
        if (IsHandleCreated) UiTheme.ApplyCaption(Handle);
        Invalidate(invalidateChildren: true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyCaption(Handle);
    }

    private static Label Label(string text, LabelTone tone = LabelTone.Normal) => new ThemeLabel(tone)
    {
        Text = text, TextAlign = ContentAlignment.MiddleLeft
    };
}
