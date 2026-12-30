using TapeLadyCaptureSuite.Models;
using TapeLadyCaptureSuite.Services;

namespace TapeLadyCaptureSuite;

internal sealed partial class MainForm
{
    private void ManageEquipment()
    {
        if (_captureState is CaptureUiState.Recording or CaptureUiState.Paused or CaptureUiState.Finalizing ||
            _videoDeviceCombo.SelectedItem is not CaptureDeviceInfo device)
        {
            MessageBox.Show(this, "Stop recording and select a capture device before managing equipment.",
                "Equipment", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        string input = _inputCombo.SelectedItem?.ToString() ?? string.Empty;
        using var dialog = new Form
        {
            Text = "Manage Equipment", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(800, 450), MinimizeBox = false, MaximizeBox = false
        };
        var equipmentList = new ListBox { Dock = DockStyle.Fill };
        var signatures = new ListBox { Dock = DockStyle.Fill, FormattingEnabled = true };
        signatures.Format += (_, e) =>
        {
            if (e.ListItem is BlankScreenProfile signature)
                e.Value = $"{signature.Name} (RGB {signature.Red:0}/{signature.Green:0}/{signature.Blue:0}" +
                    (signature.AudioCalibration is null ? ", needs learning)" : ")");
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(8) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 90));
        layout.Controls.Add(new Label { Text = "Equipment for this capture device and input", Dock = DockStyle.Fill }, 0, 0);
        layout.Controls.Add(new Label { Text = "Learned blank screens", Dock = DockStyle.Fill }, 1, 0);
        layout.Controls.Add(equipmentList, 0, 1);
        layout.Controls.Add(signatures, 1, 1);
        var equipmentButtons = new FlowLayoutPanel { Dock = DockStyle.Fill };
        var signatureButtons = new FlowLayoutPanel { Dock = DockStyle.Fill };
        layout.Controls.Add(equipmentButtons, 0, 2);
        layout.Controls.Add(signatureButtons, 1, 2);
        dialog.Controls.Add(layout);

        void RefreshSignatures()
        {
            signatures.Items.Clear();
            if (equipmentList.SelectedItem is BlankEquipmentProfile current)
                foreach (BlankScreenProfile signature in current.Signatures) signatures.Items.Add(signature);
        }
        void RefreshEquipment(BlankEquipmentProfile? selected)
        {
            equipmentList.Items.Clear();
            foreach (BlankEquipmentProfile item in _equipmentProfiles.Where(item =>
                         BlankEquipmentService.Matches(item, device.DevicePath, input)))
                equipmentList.Items.Add(item);
            if (selected is not null && equipmentList.Items.Contains(selected)) equipmentList.SelectedItem = selected;
            RefreshSignatures();
        }
        Button AddButton(FlowLayoutPanel parent, string text, EventHandler handler)
        {
            var button = new Button { Text = text, AutoSize = true };
            button.Click += handler;
            parent.Controls.Add(button);
            return button;
        }
        string NamePrompt(string title, string current = "") =>
            Microsoft.VisualBasic.Interaction.InputBox("Enter a name:", title, current).Trim();
        equipmentList.SelectedIndexChanged += (_, _) => RefreshSignatures();

        AddButton(equipmentButtons, "Add", (_, _) =>
        {
            string name = NamePrompt("Add Equipment");
            if (name.Length == 0) return;
            if (_equipmentProfiles.Any(item => BlankEquipmentService.Matches(item, device.DevicePath, input) &&
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(dialog, "An equipment profile already has that name.", "Equipment");
                return;
            }
            var added = new BlankEquipmentProfile { Name = name, VideoDevice = device.DevicePath, Input = input };
            _equipmentProfiles.Add(added);
            if (!PersistWorkflowState()) { _equipmentProfiles.Remove(added); return; }
            RefreshEquipment(added);
        });
        AddButton(equipmentButtons, "Rename", (_, _) =>
        {
            if (equipmentList.SelectedItem is not BlankEquipmentProfile current) return;
            string name = NamePrompt("Rename Equipment", current.Name);
            if (name.Length == 0 || name == current.Name) return;
            if (_equipmentProfiles.Any(item => item != current && BlankEquipmentService.Matches(item, device.DevicePath, input) &&
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(dialog, "An equipment profile already has that name.", "Equipment");
                return;
            }
            string old = current.Name;
            current.Name = name;
            if (!PersistWorkflowState()) { current.Name = old; return; }
            RefreshEquipment(current);
        });
        AddButton(equipmentButtons, "Remove", (_, _) =>
        {
            if (equipmentList.SelectedItem is not BlankEquipmentProfile current ||
                MessageBox.Show(dialog, $"Remove '{current.Name}' and its {current.Signatures.Count} learned screens?",
                    "Remove Equipment", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            int index = _equipmentProfiles.IndexOf(current);
            List<BlankEquipmentSelection> removed = _equipmentSelections.Where(item => item.EquipmentId == current.Id).ToList();
            _equipmentProfiles.Remove(current);
            _equipmentSelections.RemoveAll(item => item.EquipmentId == current.Id);
            if (!PersistWorkflowState())
            {
                _equipmentProfiles.Insert(index, current);
                _equipmentSelections.AddRange(removed);
                return;
            }
            RefreshEquipment(null);
        });
        AddButton(signatureButtons, "Rename", (_, _) =>
        {
            if (equipmentList.SelectedItem is not BlankEquipmentProfile current ||
                signatures.SelectedItem is not BlankScreenProfile signature) return;
            string name = NamePrompt("Rename Blank Screen", signature.Name);
            if (name.Length == 0 || name == signature.Name) return;
            string old = signature.Name;
            signature.Name = name;
            if (!PersistWorkflowState()) { signature.Name = old; return; }
            RefreshEquipment(current);
            signatures.SelectedItem = signature;
        });
        AddButton(signatureButtons, "Remove", (_, _) =>
        {
            if (equipmentList.SelectedItem is not BlankEquipmentProfile current ||
                signatures.SelectedItem is not BlankScreenProfile signature ||
                MessageBox.Show(dialog, $"Remove '{signature.Name}' from '{current.Name}'?", "Remove Blank Screen",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            int index = current.Signatures.IndexOf(signature);
            current.Signatures.RemoveAt(index);
            if (!PersistWorkflowState()) { current.Signatures.Insert(index, signature); return; }
            RefreshEquipment(current);
        });
        AddButton(signatureButtons, "Move to...", (_, _) =>
        {
            if (equipmentList.SelectedItem is not BlankEquipmentProfile source ||
                signatures.SelectedItem is not BlankScreenProfile signature) return;
            List<BlankEquipmentProfile> targets = _equipmentProfiles.Where(item => item != source &&
                BlankEquipmentService.Matches(item, device.DevicePath, input)).ToList();
            if (targets.Count == 0)
            {
                MessageBox.Show(dialog, "Add another equipment profile for this capture device and input first.", "Move Blank Screen");
                return;
            }
            using var picker = new Form
            {
                Text = "Move Blank Screen", StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(360, 110), FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false, MaximizeBox = false
            };
            var combo = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
            foreach (BlankEquipmentProfile target in targets) combo.Items.Add(target);
            var move = new Button { Text = "Move", Dock = DockStyle.Bottom, DialogResult = DialogResult.OK };
            picker.Controls.Add(combo);
            picker.Controls.Add(move);
            picker.AcceptButton = move;
            if (picker.ShowDialog(dialog) != DialogResult.OK || combo.SelectedItem is not BlankEquipmentProfile destination) return;
            if (MessageBox.Show(dialog, $"Move '{signature.Name}' from '{source.Name}' to '{destination.Name}'?",
                    "Move Blank Screen", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            int index = source.Signatures.IndexOf(signature);
            try { BlankEquipmentService.MoveSignature(source, destination, signature); }
            catch (InvalidOperationException ex) { MessageBox.Show(dialog, ex.Message, "Move Blank Screen"); return; }
            if (!PersistWorkflowState())
            {
                destination.Signatures.Remove(signature);
                source.Signatures.Insert(index, signature);
                return;
            }
            RefreshEquipment(source);
        });
        AddButton(signatureButtons, "Learn...", (_, _) =>
            MessageBox.Show(dialog, "Select the equipment, close this dialog, start a test recording and use Learn Blank Screen.",
                "Learn Blank Screen", MessageBoxButtons.OK, MessageBoxIcon.Information));

        RefreshEquipment(_equipmentProfileCombo.SelectedItem as BlankEquipmentProfile);
        dialog.ShowDialog(this);
        var selectedEquipment = equipmentList.SelectedItem as BlankEquipmentProfile;
        RefreshBlankProfiles(selectedEquipment);
        if (selectedEquipment is not null) RememberEquipmentSelection();
    }
}
