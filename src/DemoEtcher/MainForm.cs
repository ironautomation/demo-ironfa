using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using IronGEM.Connector;

namespace DemoEtcher
{
    /// <summary>
    /// DemoEtcher 화면: 위쪽 IronGEM 연결 상태 · 로드포트 2개(EP06) · 잡(EP07) · 챔버(값 + 그래프) · 운전 버튼 · 아래 장비 로그.
    /// </summary>
    public sealed class MainForm : Form
    {
        private readonly Chamber _chamber = new Chamber();
        private readonly EquipmentGem _gem = new EquipmentGem();
        private readonly Timer _timer = new Timer { Interval = 500 };

        // 위쪽: IronGEM
        private readonly Label _lblLink = StateLabel();
        private readonly Label _lblComm = StateLabel();
        private readonly Label _lblControl = StateLabel();

        // 가운데: 챔버
        private readonly Label _lblTemp = new Label { AutoSize = true, Font = new Font("Malgun Gothic", 26F, FontStyle.Bold), ForeColor = Color.FromArgb(210, 40, 40) };
        private readonly Label _lblSetpoint = Value();
        private readonly Label _lblPressure = Value();
        private readonly Label _lblProcess = Value();
        private readonly Label _lblCount = Value();
        private readonly TrendView _trend = new TrendView { Dock = DockStyle.Fill, MinimumSize = new Size(300, 150) };

        // 운전(EP04): 공정 실행 · 과온 시뮬레이션 · 알람 표시
        public const double ProcessSeconds = 10.0;
        private readonly Button _btnProcess = new Button { Text = "공정 실행 (10초)", AutoSize = true, Height = 32, Padding = new Padding(6, 0, 6, 0) };
        private readonly CheckBox _chkFault = new CheckBox { Text = "과온 시뮬레이션", Appearance = Appearance.Button, AutoSize = false, Size = new Size(150, 32), TextAlign = ContentAlignment.MiddleCenter }; // AutoSize면 글자가 잘림(EP04 v01)
        private readonly Label _lblAlarm = StateLabel();
        private bool _ending;

        // EP08: 챔버 온도의 주인 — 시뮬레이션(장비 프로그램) / PLC(IronServer 태그 → IronGEM)
        private readonly CheckBox _chkPlcTemp = new CheckBox { Text = "온도 ← PLC (IronServer)", Appearance = Appearance.Button, AutoSize = false, Size = new Size(200, 32), TextAlign = ContentAlignment.MiddleCenter };
        private readonly Label _lblTempCaption = Caption(TempCaptionSim);
        private const string TempCaptionSim = "챔버 온도 (1001) · 시뮬레이션";
        private const string TempCaptionPlc = "챔버 온도 (1001) · PLC ← IronServer → IronGEM";

        // 로드포트(EP06): LP1 웨이퍼 25장 · LP2 13장
        private readonly LoadPort[] _ports = { new LoadPort(1, 25), new LoadPort(2, 13) };
        private readonly LoadPortView[] _portViews = new LoadPortView[2];

        /// <summary>장비 동작 시간(초) — 실제 장비의 ID 읽기 · 매핑 · 언도킹을 흉내 냅니다.</summary>
        public const int IdReadMs = 1500;
        public const int MappingMs = 2500;
        public const int UndockMs = 1500;

        // 잡(EP07): Process Job · Control Job — 장비가 들고 있는 상태 모델
        private readonly JobQueue _jobs = new JobQueue();
        private readonly Label _lblPj = StateLabel();
        private readonly Label _lblCj = StateLabel();
        private bool _runningJob;
        private ProcessJob _shownPj;
        private ControlJob _shownCj;

        /// <summary>장비 동작 시간(초) — 셋업(레시피 · 챔버 준비) · 웨이퍼 한 장 처리.</summary>
        public const int SetupMs = 1500;
        public const int WaferMs = 1000;

        // 아래: 로그
        private readonly ListBox _log = new ListBox { Dock = DockStyle.Fill, Font = new Font("Consolas", 9.5F), IntegralHeight = false };

        public MainForm()
        {
            Text = "DemoEtcher — IronFA 입문 실습 장비 (ep08)";
            Font = new Font("Malgun Gothic", 10F);
            // EP06부터 로드포트가 생겨 창이 커졌습니다: 화면 오른쪽 절반(DemoHost는 왼쪽 절반).
            ClientSize = new Size(940, 980);
            StartPosition = FormStartPosition.Manual;
            Location = new Point(965, 0);

            BuildLayout();

            _gem.EcvChangeRequested += OnEcvChangeRequested;
            _gem.StateChanged += ShowGemState;
            _gem.SetpointSynced += (value, result) => Log(result == IronGEMProxy.SUCCESS
                ? $"IronGEM 연결됨 · ECV 2001 TempSetpoint를 장비 설정 온도 {value} ℃로 맞춤"
                : $"ECV 2001 맞추기 실패 (코드 {result}) — IronStudio에 ECV 2001이 있는지 확인하세요");
            _gem.RemoteCommandReceived += OnRemoteCommand;                 // EP05: S2F41 → 판단 → HCACK
            _gem.CommandAccepted += async (rcmd, _) => await RunCommandAsync(rcmd); // S2F42를 보낸 뒤 실제 동작
            _gem.CarrierActionReceived += OnCarrierAction;                  // EP06: S3F17 → 판단 → CAACK
            _gem.CarrierActionAccepted += async (action, ptn) => await RunCarrierActionAsync(action, ptn); // S3F18을 보낸 뒤 상태 전이
            _gem.ProcessJobCreateRequested += OnProcessJobCreate;           // EP07: S16F11 → 판단 → ACKA
            _gem.ProcessJobCreated += async id => await ReportJobAsync(EquipmentGem.CEID_PJQueued, _jobs.FindProcessJob(id), null, $"Process Job '{id}' 만듦 · QUEUED");
            _gem.ControlJobCreateRequested += OnControlJobCreate;           // EP07: S14F9 → 판단 → OBJACK
            _gem.ControlJobCreated += async id => await RunControlJobsAsync(id);
            _gem.Logged += Log;
            _gem.PlcTemperatureProblem += problem => Log(problem ?? "PLC 온도를 IronGEM에서 읽고 있습니다 (SV 1001)");
            _chkPlcTemp.CheckedChanged += (_, __) => SetPlcTemperature(_chkPlcTemp.Checked);
            _btnProcess.Click += async (_, __) => await StartProcessAsync();
            _chkFault.CheckedChanged += (_, __) =>
            {
                _chamber.HeaterFault = _chkFault.Checked;
                Log(_chkFault.Checked ? "과온 시뮬레이션 켬 — 히터 이상, 온도가 설정 온도 + 40℃까지 오릅니다" : "과온 시뮬레이션 끔 — 온도가 설정 온도로 돌아갑니다");
            };

            _timer.Tick += async (_, __) =>
            {
                var overTempChanged = _chamber.Step(_timer.Interval / 1000.0);
                ShowChamber();
                if (overTempChanged)
                {
                    await ReportOverTempAsync(_chamber.OverTemp);
                }
                if (_chamber.ProcessState == Chamber.Processing && _chamber.ProcessElapsed >= ProcessSeconds && !_ending)
                {
                    await EndProcessAsync();
                }
                await _gem.PublishAsync(_chamber);
                ShowGemState();
            };

            Load += (_, __) =>
            {
                ShowChamber();
                ShowJobs();
                ShowGemState();
                var result = _gem.Connect("127.0.0.1", 5001);
                Log(result == IronGEMProxy.SUCCESS
                    ? "IronGEM 127.0.0.1:5001 에 연결을 시작했습니다"
                    : $"IronGEM 연결 시작 실패 (코드 {result}) — IronGEM이 켜져 있는지 확인하세요");
                _timer.Start();
            };
        }

        // ---- 공정 (EP04) -----------------------------------------------------------
        // 장비는 일이 일어날 때마다 이벤트를 올립니다. 호스트에게 보낼지는 IronGEM이 호스트 설정(S2F33 · S2F35 · S2F37)대로 정합니다.
        private async Task StartProcessAsync()
        {
            if (!_chamber.StartProcess())
            {
                Log("이미 공정 중입니다");
                return;
            }
            ShowChamber();
            var result = await _gem.ReportEventAsync(_chamber, EquipmentGem.CEID_ProcessStarted);
            Log($"공정 시작 · ProcessState 1 → 이벤트 CEID {EquipmentGem.CEID_ProcessStarted} ProcessStarted ({ResultText(result)})");
        }

        private async Task EndProcessAsync()
        {
            _ending = true;
            try
            {
                var seconds = _chamber.EndProcess();
                ShowChamber();
                var dv = new Dictionary<int, string>
                {
                    [EquipmentGem.DV_ProcessTime] = seconds.ToString("0.0", CultureInfo.InvariantCulture),
                };
                var result = await _gem.ReportEventAsync(_chamber, EquipmentGem.CEID_ProcessCompleted, dv);
                Log($"공정 끝 · ProcessTime {seconds:0.0} s (DVVAL 1101) → 이벤트 CEID {EquipmentGem.CEID_ProcessCompleted} ProcessCompleted ({ResultText(result)})");
            }
            finally
            {
                _ending = false;
            }
        }

        // ---- 원격 명령 S2F41 (EP05) ------------------------------------------------
        // 여기서는 '지금 할 수 있는가'만 판단해 HCACK을 돌려줍니다. 화면 스레드에서 불리므로 오래 걸리는 일은 하지 않습니다.
        private int OnRemoteCommand(string rcmd, IReadOnlyList<KeyValuePair<string, string>> parameters)
        {
            Log($"원격 명령 S2F41 받음: RCMD '{rcmd}' · 파라미터 {parameters.Count}개");

            if (rcmd != "START")
            {
                return EquipmentGem.HCACK_InvalidCommand;          // 1 = 이 장비에 없는 명령
            }
            if (_gem.ControlState != ControlState.REMOTE)
            {
                Log("  → 제어 상태가 REMOTE가 아님 — 호스트 명령은 REMOTE에서만 받습니다");
                return EquipmentGem.HCACK_CannotNow;               // 2 = 지금은 할 수 없음
            }
            if (_chamber.ProcessState == Chamber.Processing || _jobs.Active != null)
            {
                Log("  → 이미 공정 중(또는 잡 처리 중)");
                return EquipmentGem.HCACK_CannotNow;
            }
            if (parameters.Count > 0)
            {
                return EquipmentGem.HCACK_InvalidParameter;        // 3 = START는 파라미터를 받지 않음
            }
            return EquipmentGem.HCACK_WillComplete;                // 4 = 받았음 · 끝나면 CEID 3002로 알림
        }

        private async Task RunCommandAsync(string rcmd)
        {
            if (rcmd == "START")
            {
                await StartProcessAsync();
            }
        }

        // ---- 캐리어 (EP06 · SEMI E87) ------------------------------------------------
        // 장비가 상태를 바꿀 때마다 이벤트를 올립니다. 호스트가 할 일(ID 확인 · 슬롯맵 확인)이 생기면
        // WAITING FOR HOST에서 멈추고 S3F17을 기다립니다 — 호스트가 답하기 전에는 다음 단계로 가지 않습니다.

        /// <summary>작업자가 FOUP을 올림 → TRANSFER BLOCKED → (ID 읽기) → ID WAITING FOR HOST.</summary>
        private async Task PlaceCarrierAsync(LoadPort port, string tagId)
        {
            if (string.IsNullOrWhiteSpace(tagId))
            {
                Log($"LP{port.PortId}: 캐리어 ID를 적어 주세요");
                return;
            }
            if (!port.Place(tagId))
            {
                Log($"LP{port.PortId}: 이미 캐리어가 있습니다");
                return;
            }
            await ReportCarrierAsync(port, EquipmentGem.CEID_TransferBlocked, "FOUP 올라옴 · 로드포트 TRANSFER BLOCKED");

            await Task.Delay(IdReadMs);                                   // RFID 읽는 중
            if (port.ReadId())
            {
                await ReportCarrierAsync(port, EquipmentGem.CEID_IdWaitingForHost, $"캐리어 ID '{port.CarrierId}' 읽음 · ID WAITING FOR HOST — 호스트 확인(S3F17)을 기다립니다");
            }
        }

        /// <summary>작업자가 FOUP을 내림 → READY TO LOAD.</summary>
        private async Task RemoveCarrierAsync(LoadPort port)
        {
            var id = port.CarrierId;
            if (!port.Remove())
            {
                Log($"LP{port.PortId}: READY TO UNLOAD일 때만 내릴 수 있습니다");
                return;
            }
            await ReportCarrierAsync(port, EquipmentGem.CEID_ReadyToLoad, $"FOUP '{id}' 내림 · 로드포트 READY TO LOAD");
        }

        // 여기서는 '지금 받아들일 수 있는가'만 판단해 CAACK을 돌려줍니다. 상태는 S3F18을 보낸 뒤에 바꿉니다.
        private CarrierReply OnCarrierAction(string action, string carrierId, int ptn)
        {
            Log($"캐리어 명령 S3F17 받음: {action} · 캐리어 '{carrierId}' · 포트 {ptn}");

            if (action != "ProceedWithCarrier" && action != "CancelCarrier")
            {
                return new CarrierReply(EquipmentGem.CAACK_InvalidCommand, "unsupported CARRIERACTION");
            }
            if (ptn < 1 || ptn > _ports.Length)
            {
                Log($"  → 포트 {ptn}은 없음");
                return new CarrierReply(EquipmentGem.CAACK_InvalidData, "invalid PTN");
            }
            var port = _ports[ptn - 1];
            if (!port.HasCarrier || port.IdStatus == CarrierIdStatus.IdNotRead)
            {
                Log($"  → LP{ptn}에 ID를 읽은 캐리어가 없음");
                return new CarrierReply(EquipmentGem.CAACK_InvalidState, "no carrier at port");
            }
            if (!string.Equals(port.CarrierId, carrierId, StringComparison.Ordinal))
            {
                Log($"  → 캐리어 ID가 다름 (포트 위 '{port.CarrierId}')");
                return new CarrierReply(EquipmentGem.CAACK_InvalidData, "CARRIERID mismatch");
            }
            var allowed = action == "ProceedWithCarrier"
                ? port.WaitingForHost
                : port.CanCancel;
            if (!allowed)
            {
                Log($"  → 지금 상태({LoadPort.Text(port.IdStatus)} · {LoadPort.Text(port.MapStatus)})에서는 할 수 없음");
                return new CarrierReply(EquipmentGem.CAACK_InvalidState, "invalid state");
            }
            return new CarrierReply(EquipmentGem.CAACK_Done, "");
        }

        private async Task RunCarrierActionAsync(string action, int ptn)
        {
            var port = _ports[ptn - 1];
            if (action == "ProceedWithCarrier")
            {
                switch (port.Proceed())
                {
                    case CarrierStep.IdVerified:
                        await ReportCarrierAsync(port, EquipmentGem.CEID_IdVerificationOk, "호스트가 ID 확인 · ID VERIFICATION OK → 매핑 시작");
                        await Task.Delay(MappingMs);                      // 문 열고 슬롯 매핑 중
                        if (port.ReadSlotMap())
                        {
                            await ReportCarrierAsync(port, EquipmentGem.CEID_SlotMapWaitingForHost, $"슬롯맵 읽음 {port.SlotMap} · SLOT MAP WAITING FOR HOST — 호스트 확인(S3F17)을 기다립니다");
                        }
                        break;
                    case CarrierStep.SlotMapVerified:
                        await ReportCarrierAsync(port, EquipmentGem.CEID_SlotMapVerificationOk, "호스트가 슬롯맵 확인 · SLOT MAP VERIFICATION OK → 캐리어 준비 끝(다음은 Process Job)");
                        break;
                }
                return;
            }

            var step = port.Cancel();
            switch (step)
            {
                case CarrierStep.IdFailed:
                    await ReportCarrierAsync(port, EquipmentGem.CEID_IdVerificationFailed, "호스트가 캐리어 취소 · ID VERIFICATION FAILED");
                    break;
                case CarrierStep.SlotMapFailed:
                    await ReportCarrierAsync(port, EquipmentGem.CEID_SlotMapVerificationFailed, "호스트가 캐리어 취소 · SLOT MAP VERIFICATION FAILED");
                    break;
                case CarrierStep.Canceled:
                    Log($"LP{port.PortId}: 호스트가 캐리어 취소 — 내보냅니다");
                    break;
                default:
                    return;
            }
            await Task.Delay(UndockMs);                                   // 문 닫고 언도킹 중
            if (port.MakeReadyToUnload())
            {
                await ReportCarrierAsync(port, EquipmentGem.CEID_ReadyToUnload, "로드포트 READY TO UNLOAD — FOUP을 내릴 수 있습니다");
            }
        }

        private async Task ReportCarrierAsync(LoadPort port, int ceid, string text)
        {
            ShowPorts();
            var result = await _gem.ReportCarrierEventAsync(_chamber, port, ceid);
            Log($"LP{port.PortId}: {text} → 이벤트 CEID {ceid} ({ResultText(result)})");
        }

        // ---- 잡 (EP07 · SEMI E40 · E94) ------------------------------------------------
        // 호스트는 '무엇을 할지'를 잡으로 보냅니다: Process Job(S16F11) = 자재 + 레시피, Control Job(S14F9) = 잡 묶음 · 순서.
        // 받아들일지는 장비가 판단합니다 — 자재가 정말 로드포트 위에 있고 확인이 끝났는지는 장비만 압니다.

        // S16F11: 여기서는 판단만 하고 곧바로 돌려줍니다(null = 수락). 이벤트는 S16F12를 보낸 뒤에.
        private JobError OnProcessJobCreate(PrJobRequest req)
        {
            Log($"Process Job S16F11 받음: '{req.Id}' · 캐리어 {string.Join(",", req.Carriers)} · 슬롯 {SlotText(req.Slots)} · 레시피 '{req.Recipe}'");

            JobError error = null;
            if (req.Mf != 13)
            {
                error = new JobError(JobQueue.ERR_InvalidAttributeValue, "MF must be 13 (carrier)");
            }
            else if (req.Carriers.Count != 1)
            {
                error = new JobError(JobQueue.ERR_InvalidAttributeValue, "one carrier per job");
            }
            else if (req.RecipeMethod != 1 || string.IsNullOrWhiteSpace(req.Recipe))
            {
                error = new JobError(JobQueue.ERR_InvalidAttributeValue, "recipe");
            }
            else if (!req.AutoStart)
            {
                error = new JobError(JobQueue.ERR_InvalidAttributeValue, "PRPROCESSSTART must be TRUE");
            }
            else
            {
                // 자재 확인: 이 캐리어가 로드포트 위에 있고, ID · 슬롯맵 확인이 끝났고, 슬롯에 웨이퍼가 있는가
                var job = new ProcessJob(req.Id, req.Carriers[0], req.Slots.ToArray(), req.Recipe);
                error = _jobs.TryCreateProcessJob(job, _ports);
                if (error == null)
                {
                    PortOf(job).InJob = true;   // 잡이 끝날 때까지 이 캐리어는 취소 · 반출하지 않음
                }
            }
            if (error != null)
            {
                Log($"  → 거절: ERRCODE {error.Code} {error.Text}");
            }
            ShowJobs();
            return error;
        }

        // S14F9: Control Job으로 묶을 Process Job이 모두 있는지 판단합니다.
        private JobError OnControlJobCreate(CtrlJobRequest req)
        {
            Log($"Control Job S14F9 받음: '{req.Id}' · Process Job {string.Join(",", req.PrJobIds)} · 캐리어 {string.Join(",", req.Carriers)}");

            if (!req.AutoStart)
            {
                return Reject(new JobError(JobQueue.ERR_InvalidAttributeValue, "StartMethod must be TRUE"));
            }
            foreach (var id in req.PrJobIds)
            {
                var pj = _jobs.FindProcessJob(id);
                if (pj != null && !req.Carriers.Contains(pj.CarrierId))
                {
                    return Reject(new JobError(JobQueue.ERR_InvalidAttributeValue, $"carrier {pj.CarrierId} not in CarrierInputSpec"));
                }
            }
            var error = _jobs.TryCreateControlJob(req.Id, req.PrJobIds, req.Carriers, out _);
            return error == null ? null : Reject(error);

            JobError Reject(JobError e)
            {
                Log($"  → 거절: ERRCODE {e.Code} {e.Text}");
                return e;
            }
        }

        /// <summary>
        /// Control Job 실행: QUEUED → SELECTED → EXECUTING → (Process Job마다 SETTING UP → PROCESSING → PROCESS COMPLETE)
        /// → COMPLETED → 캐리어 반출(READY TO UNLOAD). 상태가 바뀔 때마다 이벤트 하나.
        /// </summary>
        private async Task RunControlJobsAsync(string createdId)
        {
            var created = _jobs.ControlJobs.FirstOrDefault(c => c.Id == createdId);
            await ReportJobAsync(EquipmentGem.CEID_CJQueued, null, created, $"Control Job '{createdId}' 만듦 · QUEUED");
            if (_runningJob)
            {
                return;   // 앞의 잡이 끝나면 차례로 처리합니다
            }
            _runningJob = true;
            try
            {
                ControlJob cj;
                while ((cj = _jobs.ControlJobs.FirstOrDefault(c => c.State == ControlJobState.Queued)) != null)
                {
                    await RunControlJobAsync(cj);
                }
            }
            finally
            {
                _runningJob = false;
                ShowJobs();
            }
        }

        private async Task RunControlJobAsync(ControlJob cj)
        {
            cj.Select();
            await ReportJobAsync(EquipmentGem.CEID_CJSelected, null, cj, $"Control Job '{cj.Id}' SELECTED");
            cj.Execute();                                                // StartMethod TRUE — 바로 시작
            await ReportJobAsync(EquipmentGem.CEID_CJExecuting, null, cj, $"Control Job '{cj.Id}' EXECUTING");

            foreach (var pj in cj.Jobs)
            {
                var port = PortOf(pj);
                pj.SettingUp();
                await ReportJobAsync(EquipmentGem.CEID_PJSettingUp, pj, cj, $"Process Job '{pj.Id}' SETTING UP · 레시피 '{pj.Recipe}' 준비");
                await Task.Delay(SetupMs);                               // 레시피 내려받기 · 챔버 준비
                pj.StartProcessing();
                await ReportJobAsync(EquipmentGem.CEID_PJProcessing, pj, cj, $"Process Job '{pj.Id}' PROCESSING");

                foreach (var slot in pj.Slots)
                {
                    port.MarkSlot(slot, 'P');
                    _chamber.StartProcess();
                    ShowChamber();
                    ShowJobs();
                    await Task.Delay(WaferMs);                           // 웨이퍼 한 장 식각
                    _chamber.EndProcess();
                    port.MarkSlot(slot, 'D');
                    pj.WaferDone();
                    ShowChamber();
                    ShowJobs();
                }
                Log($"Process Job '{pj.Id}': 웨이퍼 {pj.Done}장 처리 끝");

                pj.Complete();
                await ReportJobAsync(EquipmentGem.CEID_PJProcessComplete, pj, cj, $"Process Job '{pj.Id}' PROCESS COMPLETE · {pj.Done}장");
            }

            cj.Complete();
            await ReportJobAsync(EquipmentGem.CEID_CJCompleted, null, cj, $"Control Job '{cj.Id}' COMPLETED");
            _jobs.Remove(cj);                                            // 끝난 잡은 사라집니다
            ShowJobs();

            // 처리가 끝난 캐리어는 내보냅니다(EP06의 READY TO UNLOAD)
            foreach (var port in _ports.Where(p => p.InJob && cj.Carriers.Contains(p.CarrierId)))
            {
                port.InJob = false;
                await Task.Delay(UndockMs);                              // 문 닫고 언도킹 중
                if (port.MakeReadyToUnload())
                {
                    await ReportCarrierAsync(port, EquipmentGem.CEID_ReadyToUnload, "처리 끝 · 로드포트 READY TO UNLOAD — FOUP을 내릴 수 있습니다");
                }
            }
        }

        private async Task ReportJobAsync(int ceid, ProcessJob pj, ControlJob cj, string text)
        {
            ShowJobs();
            var result = await _gem.ReportJobEventAsync(_chamber, ceid, pj?.Id ?? cj?.Jobs.FirstOrDefault()?.Id, cj?.Id, pj?.Done ?? 0);
            Log($"{text} → 이벤트 CEID {ceid} ({ResultText(result)})");
        }

        private LoadPort PortOf(ProcessJob pj) => _ports.First(p => p.CarrierId == pj.CarrierId && p.HasCarrier);

        private static string SlotText(IReadOnlyList<int> slots)
            => slots.Count == 0 ? "-" : slots.Count > 3 && slots.Last() - slots.First() == slots.Count - 1 ? $"{slots.First()}~{slots.Last()}" : string.Join(",", slots);

        // ---- 알람 (EP04) -----------------------------------------------------------
        private async Task ReportOverTempAsync(bool set)
        {
            ShowAlarm();
            var result = await _gem.SetAlarmAsync(EquipmentGem.ALID_OverTemp, set);
            Log(set
                ? $"과온! 온도 {_chamber.Temperature:0.0} ℃ > 설정 {_chamber.Setpoint:0.#} + {Chamber.OverTempOn:0} → 알람 {EquipmentGem.ALID_OverTemp} 발생 SetAlarm ({ResultText(result)})"
                : $"온도 정상 {_chamber.Temperature:0.0} ℃ → 알람 {EquipmentGem.ALID_OverTemp} 해제 ClearAlarm ({ResultText(result)})");
        }

        private static string ResultText(int result) => result == IronGEMProxy.SUCCESS ? "결과 0 = 성공" : $"결과 {result} = 실패";

        // ---- 호스트가 ECV를 바꾸려 할 때 ------------------------------------------
        // 범위(20 ~ 200)는 IronGEM이 먼저 검사합니다. 여기서는 '장비가 지금 받아들일 수 있는가'만 판단합니다.
        private int OnEcvChangeRequested(int ecid, string value)
        {
            if (ecid != EquipmentGem.ECV_TempSetpoint)
            {
                Log($"ECV 변경 요청 {ecid} = {value} → 수락 (EAC 0)");
                return 0; // 이 장비가 쓰지 않는 ECV는 그대로 받아들임
            }

            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var setpoint))
            {
                Log($"ECV 변경 요청 {ecid} = '{value}' → 숫자가 아님, 거절 (EAC 3)");
                return 3;
            }

            var old = _chamber.Setpoint;
            _chamber.Setpoint = setpoint;
            Log($"ECV 변경 요청 {ecid} TempSetpoint = {setpoint:0.#} → 수락 (EAC 0) · 설정 온도 {old:0.#} → {setpoint:0.#} ℃");
            ShowChamber();
            return 0;
        }

        // ---- 화면 ----------------------------------------------------------------
        private void BuildLayout()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(6) };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 로드포트(EP06)
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 잡(EP07)
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 210));

            var gem = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            gem.Controls.AddRange(new Control[] { _lblLink, _lblComm, _lblControl });
            root.Controls.Add(Group("IronGEM", gem), 0, 0);

            // EP06: 로드포트 두 개를 나란히
            var ports = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, AutoSize = true };
            ports.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            ports.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            for (var i = 0; i < _ports.Length; i++)
            {
                var port = _ports[i];
                var view = new LoadPortView(port, $"FOUP00{port.PortId}");
                view.PlaceClicked += async tag => await PlaceCarrierAsync(port, tag);
                view.RemoveClicked += async () => await RemoveCarrierAsync(port);
                view.FaultChanged += on => Log(on ? $"LP{port.PortId}: 슬롯 7 이중 슬롯 시뮬레이션 켬 — 다음 매핑에서 슬롯 7 = 4" : $"LP{port.PortId}: 이중 슬롯 시뮬레이션 끔");
                _portViews[i] = view;
                ports.Controls.Add(view, i, 0);
            }
            root.Controls.Add(Group("로드포트 (E87)", ports), 0, 1);

            // EP07: 잡 두 줄
            var jobs = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, FlowDirection = FlowDirection.TopDown };
            jobs.Controls.AddRange(new Control[] { _lblPj, _lblCj });
            root.Controls.Add(Group("잡 (E40 Process Job · E94 Control Job)", jobs), 0, 2);

            var values = new TableLayoutPanel { Dock = DockStyle.Left, ColumnCount = 2, AutoSize = true, Padding = new Padding(0, 4, 12, 0) };
            values.Controls.Add(_lblTempCaption, 0, 0);
            values.SetColumnSpan(values.GetControlFromPosition(0, 0), 2);
            values.Controls.Add(_lblTemp, 0, 1);
            values.SetColumnSpan(_lblTemp, 2);
            values.Controls.Add(Caption("설정 온도 (2001)"), 0, 2);
            values.Controls.Add(_lblSetpoint, 1, 2);
            values.Controls.Add(Caption("압력 (1002)"), 0, 3);
            values.Controls.Add(_lblPressure, 1, 3);
            values.Controls.Add(Caption("공정 상태 (1003)"), 0, 4);
            values.Controls.Add(_lblProcess, 1, 4);
            values.Controls.Add(Caption("공정 수 (1004)"), 0, 5);
            values.Controls.Add(_lblCount, 1, 5);

            var chamber = new Panel { Dock = DockStyle.Fill };
            chamber.Controls.Add(_trend);
            chamber.Controls.Add(values);
            root.Controls.Add(Group("챔버", chamber), 0, 3);

            var run = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            run.Controls.AddRange(new Control[] { _btnProcess, _chkFault, _chkPlcTemp, _lblAlarm });
            root.Controls.Add(Group("운전", run), 0, 4);

            root.Controls.Add(Group("장비 로그", _log), 0, 5);
            Controls.Add(root);
        }

        // ---- 온도의 주인 (EP08) ------------------------------------------------------
        // 실제 장비에서 챔버 온도는 PLC가 잽니다. IronStudio에서 SV 1001에 ClientID 1과 태그 이름을 넣으면
        // IronGEM이 IronServer(OPC UA)에서 그 값을 받아 호스트에게 보냅니다 — 장비 프로그램 코드는 필요 없습니다.
        // 장비 프로그램이 할 일은 하나: 1001을 더 이상 SetVariable로 올리지 않는 것.
        private void SetPlcTemperature(bool on)
        {
            _gem.PlcTemperature = on;
            _chamber.ExternalTemperature = on;
            _lblTempCaption.Text = on ? TempCaptionPlc : TempCaptionSim;
            if (on && _chkFault.Checked)
            {
                _chkFault.Checked = false;
            }
            _chkFault.Enabled = !on;   // PLC 온도에는 히터 이상 시뮬레이션이 없습니다
            Log(on
                ? "온도 ← PLC: SV 1001을 SetVariable로 올리지 않고, IronGEM이 받은 PLC 값을 읽습니다"
                : "온도 ← 시뮬레이션: 다시 장비 프로그램이 SV 1001을 올립니다");
        }

        private void ShowChamber()
        {
            _lblTemp.Text = $"{_chamber.Temperature:0.0} ℃";
            _lblSetpoint.Text = $"{_chamber.Setpoint:0.0} ℃";
            _lblPressure.Text = $"{_chamber.Pressure:0.00} mTorr";
            _lblProcess.Text = _chamber.ProcessState == Chamber.Processing
                ? $"1  Processing  {_chamber.ProcessElapsed:0}/{ProcessSeconds:0} s"
                : "0  Idle";
            _lblCount.Text = _chamber.ProcessCount.ToString(CultureInfo.InvariantCulture);
            _btnProcess.Enabled = _chamber.ProcessState == Chamber.Idle && _jobs.Active == null;
            ShowAlarm();
            ShowPorts();
            _trend.Add(_chamber.Temperature, _chamber.Setpoint);
        }

        private void ShowJobs()
        {
            // 끝난 잡은 목록에서 사라지지만, 화면에는 마지막 상태(PROCESS COMPLETE · COMPLETED)를 남겨 둡니다.
            var cj = _jobs.Active ?? _jobs.ControlJobs.FirstOrDefault();
            var pj = cj?.Jobs.FirstOrDefault(j => j.State == ProcessJobState.SettingUp || j.State == ProcessJobState.Processing)
                     ?? cj?.Jobs.FirstOrDefault()
                     ?? _jobs.ProcessJobs.LastOrDefault();
            if (pj != null && pj != _shownPj && _shownCj != null && !_jobs.ControlJobs.Contains(_shownCj))
            {
                _shownCj = null;   // 새 Process Job이 생기면 지난 Control Job 표시는 지움
            }
            _shownPj = pj ?? _shownPj;
            _shownCj = cj ?? _shownCj;
            pj = _shownPj;
            cj = _shownCj;
            SetState(_lblPj,
                pj == null ? "Process Job: -" : $"Process Job  {pj.Id}   {ProcessJob.Text(pj.State)}   {pj.Done}/{pj.Slots.Count}장   {pj.CarrierId} · {pj.Recipe}",
                pj == null ? Color.Gainsboro : pj.State == ProcessJobState.Processing ? Color.PaleGreen : pj.State == ProcessJobState.ProcessComplete ? Color.LightSkyBlue : Color.Khaki);
            SetState(_lblCj,
                cj == null ? "Control Job: -" : $"Control Job  {cj.Id}   {ControlJob.Text(cj.State)}   Process Job {string.Join(",", cj.Jobs.Select(j => j.Id))}",
                cj == null ? Color.Gainsboro : cj.State == ControlJobState.Executing ? Color.PaleGreen : cj.State == ControlJobState.Completed ? Color.LightSkyBlue : Color.Khaki);
            ShowPorts();
        }

        private void ShowPorts()
        {
            foreach (var view in _portViews)
            {
                view?.ShowState();
            }
        }

        private void ShowAlarm()
        {
            SetState(_lblAlarm,
                _chamber.OverTemp ? $"알람 {EquipmentGem.ALID_OverTemp} OverTemp: 발생" : $"알람 {EquipmentGem.ALID_OverTemp} OverTemp: 정상",
                _chamber.OverTemp ? Color.LightSalmon : Color.Gainsboro);
        }

        private void ShowGemState()
        {
            SetState(_lblLink, _gem.Linked ? "IronGEM: 연결됨" : "IronGEM: 연결 안 됨", _gem.Linked ? Color.PaleGreen : Color.LightSalmon);

            if (!_gem.Linked)
            {
                SetState(_lblComm, "호스트 통신: -", Color.Gainsboro);
                SetState(_lblControl, "제어 상태: -", Color.Gainsboro);
                return;
            }

            var comm = _gem.CommState;
            SetState(_lblComm, $"호스트 통신: {comm}", comm == CommunicationState.COMMUNICATING ? Color.PaleGreen : Color.Gainsboro);

            var control = _gem.ControlState;
            var text = control switch
            {
                ControlState.REMOTE => "ONLINE REMOTE",
                ControlState.LOCAL => "ONLINE LOCAL",
                ControlState.HOST_OFFLINE => "HOST OFFLINE",
                ControlState.EQUIP_OFFLINE => "EQUIPMENT OFFLINE",
                _ => control.ToString(),
            };
            SetState(_lblControl, $"제어 상태: {text}", control == ControlState.REMOTE || control == ControlState.LOCAL ? Color.PaleGreen : Color.Gainsboro);
        }

        private void Log(string text)
        {
            _log.Items.Add($"{DateTime.Now:HH:mm:ss}  {text}");
            _log.TopIndex = Math.Max(0, _log.Items.Count - 1);
        }

        private static void SetState(Label label, string text, Color back)
        {
            label.Text = text;
            label.BackColor = back;
        }

        private static Label StateLabel() => new Label { AutoSize = true, Padding = new Padding(8, 5, 8, 5), Margin = new Padding(3, 3, 6, 3) };

        private static Label Value() => new Label { AutoSize = true, Font = new Font("Malgun Gothic", 11F, FontStyle.Bold), Padding = new Padding(0, 4, 0, 4) };

        private static Label Caption(string text) => new Label { Text = text, AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(0, 6, 8, 4) };

        private static GroupBox Group(string text, Control content)
        {
            var g = new GroupBox { Text = text, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(6) };
            g.Controls.Add(content);
            return g;
        }
    }
}
