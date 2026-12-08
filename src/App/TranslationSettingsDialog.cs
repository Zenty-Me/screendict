using System;
using System.Drawing;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows.Forms;
using ScreenDict.Core;
using ScreenDict.Net;

namespace ScreenDict.App
{
    /// <summary>
    /// Modal dialog for selecting the sentence/in-place translation provider and configuring
    /// an optional OpenAI-compatible endpoint.
    /// </summary>
    internal sealed class TranslationSettingsDialog : Form
    {
        private readonly Func<TranslationSettingsDraft, Task<string>> _apply;
        private readonly ComboBox _providerBox;
        private readonly TextBox _baseUrlBox;
        private readonly TextBox _apiKeyBox;
        private readonly CheckBox _showKeyBox;
        private readonly TextBox _modelBox;
        private readonly NumericUpDown _timeoutBox;
        private readonly Label _statusLabel;
        private readonly Button _saveButton;
        private readonly Button _cancelButton;
        private bool _saving;

        internal sealed class TranslationSettingsDraft
        {
            public string Provider;
            public string BaseUrl;
            public string ApiKey;
            public string Model;
            public int TimeoutMs;
        }

        public TranslationSettingsDialog(AppSettings current, Func<TranslationSettingsDraft, Task<string>> apply)
        {
            if (current == null) throw new ArgumentNullException("current");
            if (apply == null) throw new ArgumentNullException("apply");
            _apply = apply;

            Text = "翻译源设置";
            Font = new Font("Microsoft YaHei UI", 9f); // system UI font
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(460, 310);

            int labelX = 18;
            int fieldX = 112;
            int fieldW = 326;
            int y = 18;
            int rowH = 34;

            Controls.Add(MakeLabel("翻译源", labelX, y + 4));
            _providerBox = new ComboBox
            {
                Location = new Point(fieldX, y),
                Size = new Size(fieldW, 24),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            _providerBox.Items.Add("Google 翻译（免 Key，失败自动兜底有道）");
            _providerBox.Items.Add("有道翻译（免 Key）");
            _providerBox.Items.Add("自定义 OpenAI 兼容接口");
            _providerBox.SelectedIndex = ProviderToIndex(current.TranslationProvider);
            _providerBox.SelectedIndexChanged += delegate { UpdateOpenAiFieldsEnabled(); };
            Controls.Add(_providerBox);
            y += rowH + 4;

            Controls.Add(MakeLabel("Base URL", labelX, y + 4));
            _baseUrlBox = new TextBox
            {
                Location = new Point(fieldX, y),
                Size = new Size(fieldW, 24),
                Text = current.OpenAiBaseUrl ?? ""
            };
            Controls.Add(_baseUrlBox);
            y += rowH;

            Controls.Add(MakeLabel("API Key", labelX, y + 4));
            _apiKeyBox = new TextBox
            {
                Location = new Point(fieldX, y),
                Size = new Size(fieldW - 62, 24),
                UseSystemPasswordChar = true,
                Text = current.OpenAiApiKey ?? ""
            };
            Controls.Add(_apiKeyBox);

            _showKeyBox = new CheckBox
            {
                Text = "显示",
                Location = new Point(fieldX + fieldW - 56, y + 3),
                AutoSize = true
            };
            _showKeyBox.CheckedChanged += delegate { _apiKeyBox.UseSystemPasswordChar = !_showKeyBox.Checked; };
            Controls.Add(_showKeyBox);
            y += rowH;

            Controls.Add(MakeLabel("Model", labelX, y + 4));
            _modelBox = new TextBox
            {
                Location = new Point(fieldX, y),
                Size = new Size(fieldW, 24),
                Text = current.OpenAiModel ?? ""
            };
            Controls.Add(_modelBox);
            y += rowH;

            Controls.Add(MakeLabel("超时（秒）", labelX, y + 4));
            int timeoutSec = OpenAiSentenceProvider.ClampTimeout(current.OpenAiTimeoutMs) / 1000;
            _timeoutBox = new NumericUpDown
            {
                Location = new Point(fieldX, y),
                Size = new Size(88, 24),
                Minimum = OpenAiSentenceProvider.MinTimeoutMs / 1000,
                Maximum = OpenAiSentenceProvider.MaxTimeoutMs / 1000,
                Value = timeoutSec
            };
            Controls.Add(_timeoutBox);

            var hint = new Label
            {
                Text = "兼容 DeepSeek / Qwen / Gemini / 本地 Ollama 等",
                ForeColor = SystemColors.GrayText,
                Location = new Point(fieldX + 98, y + 4),
                Size = new Size(fieldW - 98, 20)
            };
            Controls.Add(hint);
            y += rowH + 6;

            _statusLabel = new Label
            {
                Location = new Point(labelX, y),
                Size = new Size(420, 38),
                ForeColor = Color.FromArgb(180, 40, 40),
                Text = ""
            };
            Controls.Add(_statusLabel);
            y += 44;

            _saveButton = new Button
            {
                Text = "保存",
                Location = new Point(272, y),
                Size = new Size(80, 28)
            };
            _saveButton.Click += OnSaveClick;
            Controls.Add(_saveButton);

            _cancelButton = new Button
            {
                Text = "取消",
                Location = new Point(358, y),
                Size = new Size(80, 28),
                DialogResult = DialogResult.Cancel
            };
            Controls.Add(_cancelButton);

            AcceptButton = _saveButton;
            CancelButton = _cancelButton;
            UpdateOpenAiFieldsEnabled();
        }

        private static Label MakeLabel(string text, int x, int y)
        {
            return new Label
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(90, 20)
            };
        }

        private static int ProviderToIndex(string provider)
        {
            string p = SettingsFile.NormalizeProvider(provider);
            if (p == "youdao") return 1;
            if (p == "openai") return 2;
            return 0;
        }

        private string IndexToProvider(int index)
        {
            if (index == 1) return "youdao";
            if (index == 2) return "openai";
            return "google";
        }

        private void UpdateOpenAiFieldsEnabled()
        {
            bool isOpenAi = _providerBox.SelectedIndex == 2;
            _baseUrlBox.Enabled = isOpenAi;
            _apiKeyBox.Enabled = isOpenAi;
            _showKeyBox.Enabled = isOpenAi;
            _modelBox.Enabled = isOpenAi;
            _timeoutBox.Enabled = isOpenAi;
            if (!isOpenAi) _statusLabel.Text = "";
        }

        private async void OnSaveClick(object sender, EventArgs e)
        {
            if (_saving) return;
            string provider = IndexToProvider(_providerBox.SelectedIndex);
            string baseUrl = (_baseUrlBox.Text ?? "").Trim();
            string apiKey = (_apiKeyBox.Text ?? "").Trim();
            string model = (_modelBox.Text ?? "").Trim();
            int timeoutMs = (int)_timeoutBox.Value * 1000;

            if (provider == "openai")
            {
                if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    _statusLabel.Text = "请填写以 http:// 或 https:// 开头的 Base URL（如 https://api.deepseek.com/v1）。";
                    _baseUrlBox.Focus();
                    return;
                }
                if (model.Length == 0)
                {
                    _statusLabel.Text = "请填写模型名称（Model，如 deepseek-chat / qwen-plus）。";
                    _modelBox.Focus();
                    return;
                }
            }

            _saving = true;
            _saveButton.Enabled = false;
            _statusLabel.ForeColor = SystemColors.GrayText;
            _statusLabel.Text = "正在保存…";

            try
            {
                string error = await _apply(new TranslationSettingsDraft
                {
                    Provider = provider,
                    BaseUrl = baseUrl,
                    ApiKey = apiKey,
                    Model = model,
                    TimeoutMs = timeoutMs
                });

                if (!string.IsNullOrEmpty(error))
                {
                    _statusLabel.ForeColor = Color.FromArgb(180, 40, 40);
                    _statusLabel.Text = error;
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception ex)
            {
                _statusLabel.ForeColor = Color.FromArgb(180, 40, 40);
                _statusLabel.Text = "保存失败：" + ex.Message;
            }
            finally
            {
                _saving = false;
                if (!IsDisposed) _saveButton.Enabled = true;
            }
        }
    }
}
