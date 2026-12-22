using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Deceive.Properties;

namespace Deceive;

// Lets the user tick the friends who see their real status, instead of typing Riot IDs.
internal sealed class FriendPickerForm : Form
{
    private readonly List<FriendItem> _friends;
    private readonly HashSet<string> _checked = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBox _search;
    private readonly CheckedListBox _list;
    private readonly Label _count;
    private bool _populating;

    internal FriendPickerForm(IEnumerable<string> friends, IEnumerable<string> currentList)
    {
        var friendSet = new HashSet<string>(friends, StringComparer.OrdinalIgnoreCase);
        var current = currentList.ToList();
        _checked.UnionWith(current);

        // Keep listed IDs that aren't in the friends list (yet), so they can still be unticked.
        _friends = friendSet.Select(id => new FriendItem(id, true))
            .Concat(current.Where(id => !friendSet.Contains(id)).Select(id => new FriendItem(id, false)))
            .OrderBy(item => item.RiotId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Text = StartupHandler.DeceiveTitle + " - Friends Who See You Online";
        Icon = Resources.DeceiveIcon;
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Font;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(440, 540);
        MinimumSize = new Size(360, 400);
        MaximizeBox = false;
        MinimizeBox = false;

        var note = new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Text = friendSet.Count == 0
                ? "Your friends list hasn't loaded yet. Log in to the Riot Client, then open this window again."
                : "Ticked friends see your real status. Everyone else sees you as offline or mobile, as set in Status Type.",
            MaximumSize = new Size(410, 0)
        };

        _search = new TextBox { Dock = DockStyle.Fill };
        _search.TextChanged += (_, _) => Populate();

        _list = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false };
        _list.ItemCheck += OnItemCheck;

        _count = new Label { AutoSize = true, Anchor = AnchorStyles.Left };

        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var clear = new Button { Text = "Untick All", AutoSize = true };
        clear.Click += (_, _) =>
        {
            _checked.Clear();
            Populate();
        };
        AcceptButton = ok;
        CancelButton = cancel;

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, WrapContents = false
        };
        buttons.Controls.AddRange(new Control[] { cancel, ok, clear });

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10) };
        layout.Controls.Add(note);
        layout.Controls.Add(new Label { Text = "Search:", AutoSize = true, Margin = new Padding(3, 10, 3, 0) });
        layout.Controls.Add(_search);
        layout.Controls.Add(_list);
        layout.Controls.Add(_count);
        layout.Controls.Add(buttons);
        for (var i = 0; i < layout.Controls.Count; i++)
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles[3] = new RowStyle(SizeType.Percent, 100);
        Controls.Add(layout);

        // Opened from the tray, so it would otherwise appear behind the game.
        Shown += (_, _) =>
        {
            Activate();
            _search.Focus();
        };

        Populate();
    }

    public List<string> SelectedFriends => _friends.Where(item => _checked.Contains(item.RiotId)).Select(item => item.RiotId).ToList();

    private void Populate()
    {
        var filter = _search.Text.Trim();

        _populating = true;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var item in _friends.Where(item => filter.Length == 0 || item.RiotId.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
            _list.Items.Add(item, _checked.Contains(item.RiotId));
        _list.EndUpdate();
        _populating = false;

        UpdateCount();
    }

    private void OnItemCheck(object sender, ItemCheckEventArgs e)
    {
        if (_populating)
            return;

        var item = (FriendItem)_list.Items[e.Index];
        if (e.NewValue == CheckState.Checked)
            _checked.Add(item.RiotId);
        else
            _checked.Remove(item.RiotId);

        UpdateCount();
    }

    private void UpdateCount() => _count.Text = _checked.Count == 1 ? "1 friend ticked" : _checked.Count + " friends ticked";

    private sealed class FriendItem
    {
        public FriendItem(string riotId, bool inFriendsList)
        {
            RiotId = riotId;
            InFriendsList = inFriendsList;
        }

        public string RiotId { get; }
        private bool InFriendsList { get; }

        public override string ToString() => InFriendsList ? RiotId : RiotId + "   (not in your friends list)";
    }
}
