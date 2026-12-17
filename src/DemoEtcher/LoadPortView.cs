using System;
using System.Drawing;
using System.Windows.Forms;

namespace DemoEtcher
{
    /// <summary>
    /// 로드포트 하나의 화면(EP06): E87 상태 세 줄 · 캐리어 ID · 슬롯맵 25칸 · 작업자 버튼(FOUP 올리기 · 내리기).
    /// </summary>
    public sealed class LoadPortView : Panel
    {
        private readonly LoadPort _port;
        private readonly Label _lblTitle = new Label { AutoSize = true, Font = new Font("Malgun Gothic", 12F, FontStyle.Bold), Padding = new Padding(0, 2, 0, 4) };
        private readonly Label _lblTransfer = State();
        private readonly Label _lblCarrier = new Label { AutoSize = true, Font = new Font("Consolas", 13F, FontStyle.Bold), Padding = new Padding(4, 3, 4, 3) };
        private readonly Label _lblId = State();
        private readonly Label _lblMap = State();
        private readonly SlotMapView _slots = new SlotMapView { Height = 46, Dock = DockStyle.Fill, Margin = new Padding(3, 6, 3, 3) };
        private readonly TextBox _txtTag = new TextBox { Width = 110 };
        private readonly Button _btnPlace = new Button { Text = "FOUP 올리기", AutoSize = true, Height = 30 };
        private readonly Button _btnRemove = new Button { Text = "FOUP 내리기", AutoSize = true, Height = 30 };
        private readonly CheckBox _chkFault = new CheckBox { Text = "슬롯 7 이중", AutoSize = true, Padding = new Padding(4, 6, 0, 0) };

        public LoadPortView(LoadPort port, string defaultTag)
        {
            _port = port;
            Dock = DockStyle.Fill;
            AutoSize = true;
            Padding = new Padding(4);
            Margin = new Padding(4);
            BorderStyle = BorderStyle.FixedSingle;
            _txtTag.Text = defaultTag;
            _lblTitle.Text = $"LP{port.PortId}   (PTN {port.PortId} · 웨이퍼 {port.WaferCount}장)";

            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var row = 0;
            grid.Controls.Add(_lblTitle, 0, row);
            grid.SetColumnSpan(_lblTitle, 2);
            row++;
            AddRow(grid, ref row, "로드포트", _lblTransfer);
            AddRow(grid, ref row, "캐리어 ID", _lblCarrier);
            AddRow(grid, ref row, "ID 상태", _lblId);
            AddRow(grid, ref row, "슬롯맵 상태", _lblMap);
            grid.Controls.Add(_slots, 0, row);
            grid.SetColumnSpan(_slots, 2);
            row++;

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            buttons.Controls.AddRange(new Control[] { _txtTag, _btnPlace, _btnRemove, _chkFault });
            grid.Controls.Add(buttons, 0, row);
            grid.SetColumnSpan(buttons, 2);
            Controls.Add(grid);

            _btnPlace.Click += (_, __) => PlaceClicked?.Invoke(_txtTag.Text);
            _btnRemove.Click += (_, __) => RemoveClicked?.Invoke();
            _chkFault.CheckedChanged += (_, __) =>
            {
                _port.DoubleSlotFault = _chkFault.Checked;
                FaultChanged?.Invoke(_chkFault.Checked);
            };
            ShowState();
        }

        /// <summary>작업자가 [FOUP 올리기]를 누름. 인수 = FOUP의 RFID 태그 ID.</summary>
        public event Action<string> PlaceClicked;

        public event Action RemoveClicked;

        public event Action<bool> FaultChanged;

        public void ShowState()
        {
            var t = _port.Transfer;
            SetState(_lblTransfer, LoadPort.Text(t), t == TransferState.ReadyToLoad ? Color.Gainsboro : t == TransferState.ReadyToUnload ? Color.LightSkyBlue : Color.Khaki);
            _lblCarrier.Text = _port.HasCarrier ? (string.IsNullOrEmpty(_port.CarrierId) ? "(읽는 중…)" : _port.CarrierId) : "-";
            SetState(_lblId, LoadPort.Text(_port.IdStatus), StatusColor(_port.IdStatus == CarrierIdStatus.WaitingForHost, _port.IdStatus == CarrierIdStatus.VerificationOk, _port.IdStatus == CarrierIdStatus.VerificationFailed));
            SetState(_lblMap, LoadPort.Text(_port.MapStatus), StatusColor(_port.MapStatus == SlotMapStatus.WaitingForHost, _port.MapStatus == SlotMapStatus.VerificationOk, _port.MapStatus == SlotMapStatus.VerificationFailed));
            _slots.Map = _port.SlotMap;
            _slots.Progress = _port.Progress;   // EP07: 처리 중 · 처리 끝
            _btnPlace.Enabled = t == TransferState.ReadyToLoad;
            _btnRemove.Enabled = t == TransferState.ReadyToUnload;
            _txtTag.Enabled = t == TransferState.ReadyToLoad;
        }

        private static Color StatusColor(bool waiting, bool ok, bool failed)
            => waiting ? Color.Gold : ok ? Color.PaleGreen : failed ? Color.LightSalmon : Color.Gainsboro;

        private static void AddRow(TableLayoutPanel grid, ref int row, string caption, Control value)
        {
            grid.Controls.Add(new Label { Text = caption, AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(0, 6, 8, 2) }, 0, row);
            grid.Controls.Add(value, 1, row);
            row++;
        }

        private static Label State() => new Label { AutoSize = true, Padding = new Padding(8, 4, 8, 4), Margin = new Padding(3, 2, 3, 2) };

        private static void SetState(Label label, string text, Color back)
        {
            if (label.Text != text)
            {
                label.Text = text;
            }
            label.BackColor = back;
        }
    }

    /// <summary>
    /// 슬롯맵 25칸: 슬롯 1(왼쪽) → 25(오른쪽). 회색 = 읽기 전 · 흰색 = 빈 슬롯(1) · 파랑 = 정상(3) · 빨강 = 이중(4).
    /// EP07: 주황 = 처리 중 · 초록 = 처리 끝.
    /// </summary>
    public sealed class SlotMapView : Control
    {
        private string _map = string.Empty;
        private string _progress = string.Empty;

        public SlotMapView()
        {
            DoubleBuffered = true;
            Font = new Font("Malgun Gothic", 7.5F);
        }

        public string Map
        {
            get => _map;
            set
            {
                value ??= string.Empty;
                if (value != _map)
                {
                    _map = value;
                    Invalidate();
                }
            }
        }

        public string Progress
        {
            get => _progress;
            set
            {
                value ??= string.Empty;
                if (value != _progress)
                {
                    _progress = value;
                    Invalidate();
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            var n = LoadPort.Slots;
            var w = (Width - 2) / (float)n;
            var h = Height - 16;
            for (var i = 0; i < n; i++)
            {
                var c = i < _map.Length ? _map[i] : ' ';
                var fill = c switch
                {
                    '3' => Color.SteelBlue,
                    '1' => Color.White,
                    '4' => Color.Crimson,
                    '5' => Color.DarkOrange,
                    _ => Color.Gainsboro,
                };
                var p = i < _progress.Length ? _progress[i] : '-';
                if (p == 'P')
                {
                    fill = Color.DarkOrange;
                }
                else if (p == 'D')
                {
                    fill = Color.SeaGreen;
                }
                var r = new RectangleF(1 + i * w + 1, 1, w - 2, h);
                using (var b = new SolidBrush(fill))
                {
                    g.FillRectangle(b, r);
                }
                g.DrawRectangle(Pens.Gray, r.X, r.Y, r.Width, r.Height);
                var slot = i + 1;
                if (slot == 1 || slot % 5 == 0)
                {
                    TextRenderer.DrawText(g, slot.ToString(), Font, new Rectangle((int)(1 + i * w - 4), h + 2, (int)w + 8, 14), Color.DimGray, TextFormatFlags.HorizontalCenter);
                }
            }
        }
    }
}
