using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using IronGEM.Connector;

namespace DemoEtcher
{
    /// <summary>
    /// DemoEtcher와 IronGEM 사이의 연결 — 장비 프로그램에서 IronGEM.Connector를 쓰는 곳은 이 파일 하나입니다.
    ///   ① 연결: 이벤트 등록 → Initialize → Start
    ///   ② 올리기: SV · DVVAL(SetVariable) · 이벤트(SetEvent) · 알람(SetAlarm · ClearAlarm)
    ///      EP08: PLC가 주인인 SV(1001)는 올리지 않고 IronGEM에서 읽기만(GetVariable)
    ///   ③ 받기: 호스트의 ECV 변경 요청(GEMReqChangeECV) · 원격 명령 S2F41 · 캐리어 명령 S3F17
    ///          · Process Job S16F11 · Control Job S14F9(GEMUserMsgReceived)
    /// 번호는 IronStudio에서 만든 번호와 같아야 합니다(docs/ep03.md ~ ep08.md).
    /// </summary>
    public sealed class EquipmentGem
    {
        // ---- IronStudio에서 정한 번호 ------------------------------------------
        public const int SV_ChamberTemp = 1001;      // SV F4 degC
        public const int SV_ChamberPressure = 1002;  // SV F4 mTorr
        public const int SV_ProcessState = 1003;     // SV U1 (0 Idle · 1 Processing)
        public const int SV_ProcessCount = 1004;     // SV U4 — 지금까지 끝낸 공정 수 (EP05)
        public const int DV_ProcessTime = 1101;      // DVVAL F4 sec — 공정이 끝난 순간의 공정 시간
        public const int ECV_TempSetpoint = 2001;    // ECV F4 degC · 20 ~ 200 · 기본 60
        public const int CEID_ProcessStarted = 3001;
        public const int CEID_ProcessCompleted = 3002;
        public const int ALID_OverTemp = 5001;       // ALCD 2(장비 안전) · Chamber over temperature

        // ---- EP06 · 300mm 캐리어 (SEMI E87) ----------------------------------------
        // 이벤트에 실을 값(DVVAL) — 이벤트 직전에 올립니다. 포트 두 개가 같은 VID를 씁니다(어느 포트인지는 PortID).
        public const int DV_PortID = 1201;           // DVVAL U1 — 포트 번호 PTN
        public const int DV_CarrierID = 1202;        // DVVAL ASCII — 읽은 캐리어 ID
        public const int DV_SlotMap = 1203;          // DVVAL ASCII — 슬롯 1 → 25 (1 빈 슬롯 · 3 정상 · 4 이중)
        // 상태가 바뀔 때마다 이벤트 하나 (E87 상태 전이)
        public const int CEID_ReadyToLoad = 3101;            // 로드포트 → READY TO LOAD (FOUP을 내림)
        public const int CEID_TransferBlocked = 3102;        // 로드포트 → TRANSFER BLOCKED (FOUP이 올라옴)
        public const int CEID_IdWaitingForHost = 3103;       // 캐리어 ID → WAITING FOR HOST (ID를 읽음)
        public const int CEID_IdVerificationOk = 3104;       // 캐리어 ID → ID VERIFICATION OK
        public const int CEID_IdVerificationFailed = 3105;   // 캐리어 ID → ID VERIFICATION FAILED
        public const int CEID_SlotMapWaitingForHost = 3106;  // 슬롯맵 → WAITING FOR HOST (매핑 끝)
        public const int CEID_SlotMapVerificationOk = 3107;  // 슬롯맵 → SLOT MAP VERIFICATION OK
        public const int CEID_SlotMapVerificationFailed = 3108; // 슬롯맵 → SLOT MAP VERIFICATION FAILED
        public const int CEID_ReadyToUnload = 3109;          // 로드포트 → READY TO UNLOAD (내보낼 준비 끝)

        // ---- EP07 · 300mm 잡 (SEMI E40 Process Job · E94 Control Job) --------------
        public const int DV_PRJobID = 1301;          // DVVAL ASCII — Process Job ID
        public const int DV_CtrlJobID = 1302;        // DVVAL ASCII — Control Job ID
        public const int DV_WafersDone = 1303;       // DVVAL U1 — 이 Process Job에서 끝낸 웨이퍼 수
        public const int CEID_PJQueued = 3201;           // Process Job → QUEUED (S16F11로 만들어짐)
        public const int CEID_PJSettingUp = 3202;        // Process Job → SETTING UP
        public const int CEID_PJProcessing = 3203;       // Process Job → PROCESSING
        public const int CEID_PJProcessComplete = 3204;  // Process Job → PROCESS COMPLETE
        public const int CEID_CJQueued = 3211;           // Control Job → QUEUED (S14F9로 만들어짐)
        public const int CEID_CJSelected = 3212;         // Control Job → SELECTED
        public const int CEID_CJExecuting = 3213;        // Control Job → EXECUTING
        public const int CEID_CJCompleted = 3214;        // Control Job → COMPLETED

        // ---- S3F18 CAACK (SEMI E87) ---------------------------------------------
        public const int CAACK_Done = 0;             // 수행했음
        public const int CAACK_InvalidCommand = 1;   // 없는 명령(CARRIERACTION)
        public const int CAACK_CannotNow = 2;        // 지금은 할 수 없음
        public const int CAACK_InvalidData = 3;      // 데이터 오류(포트 번호 · 캐리어 ID)
        public const int CAACK_WillComplete = 4;     // 받았음 — 끝나면 이벤트로 알림
        public const int CAACK_InvalidState = 5;     // 거절 — 지금 상태에서는 할 수 없는 명령

        // ---- S2F42 HCACK (SEMI E5) ----------------------------------------------
        public const int HCACK_Done = 0;             // 수행했음
        public const int HCACK_InvalidCommand = 1;   // 없는 명령
        public const int HCACK_CannotNow = 2;        // 지금은 할 수 없음
        public const int HCACK_InvalidParameter = 3; // 파라미터 오류
        public const int HCACK_WillComplete = 4;     // 받았음 — 끝나면 이벤트로 알림

        private readonly IronGEMProxy _proxy = new IronGEMProxy();

        // 주기적인 SV 갱신과 이벤트 보고가 섞이지 않게 합니다.
        // (이벤트 직전에 올린 값이 오래된 주기 값으로 덮이면 S6F11에 옛 값이 실립니다.)
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        /// <summary>IronGEM(gRPC)과 통하는지 — 마지막 SetVariable 결과로 판단합니다.</summary>
        public bool Linked { get; private set; }

        /// <summary>
        /// EP08: SV 1001 ChamberTemp의 주인이 PLC(IronServer 태그)인지.
        /// 켜면 장비 프로그램은 1001을 SetVariable로 올리지 않습니다 — 올리면 IronGEM이 받은 PLC 값과 번갈아 덮어써집니다.
        /// 대신 IronGEM이 들고 있는 1001 값(= PLC 값)을 GetVariable로 읽어 화면에 씁니다.
        /// </summary>
        public bool PlcTemperature { get; set; }

        /// <summary>EP08: 1001을 읽은 결과(값이 없으면 null). 같은 결과가 이어지면 다시 알리지 않습니다.</summary>
        public event Action<string> PlcTemperatureProblem;
        private string _lastPlcProblem;

        /// <summary>호스트가 ECV를 바꾸려 할 때. 반환값이 EAC입니다(0 = 수락).</summary>
        public event Func<int, string, int> EcvChangeRequested;

        /// <summary>
        /// 호스트의 원격 명령(S2F41). 인수: RCMD · 파라미터(CPNAME, CPVAL) 목록. 반환값이 S2F42의 HCACK입니다.
        /// 명령을 '할 수 있는지' 판단만 하고 곧바로 돌려주세요 — 실제 동작은 S2F42를 보낸 뒤에 시작합니다(CommandAccepted).
        /// </summary>
        public event Func<string, IReadOnlyList<KeyValuePair<string, string>>, int> RemoteCommandReceived;

        /// <summary>S2F42를 보낸 뒤 — HCACK이 0 또는 4이면 여기서 실제 동작을 시작합니다.</summary>
        public event Action<string, int> CommandAccepted;

        /// <summary>
        /// 호스트의 캐리어 명령(S3F17, EP06). 인수: CARRIERACTION · CARRIERID · PTN. 반환값: S3F18의 CAACK과 오류 설명.
        /// S2F41과 같은 규칙 — 판단만 하고 곧바로 돌려주세요. 상태를 바꾸고 이벤트를 올리는 일은 S3F18을 보낸 뒤(CarrierActionAccepted).
        /// </summary>
        public event Func<string, string, int, CarrierReply> CarrierActionReceived;

        /// <summary>S3F18을 보낸 뒤 — CAACK이 0이면 여기서 상태를 바꾸고 이벤트를 올립니다. 인수: CARRIERACTION · PTN.</summary>
        public event Action<string, int> CarrierActionAccepted;

        /// <summary>
        /// 호스트의 Process Job 생성(S16F11, EP07). 반환값이 null이면 수락(S16F12 ACKA TRUE), 아니면 거절 이유.
        /// S2F41 · S3F17과 같은 규칙 — 판단만 하고 곧바로 돌려주세요. 이벤트는 S16F12를 보낸 뒤(ProcessJobCreated).
        /// </summary>
        public event Func<PrJobRequest, JobError> ProcessJobCreateRequested;

        /// <summary>S16F12 ACKA TRUE를 보낸 뒤. 인수: PRJOBID.</summary>
        public event Action<string> ProcessJobCreated;

        /// <summary>호스트의 Control Job 생성(S14F9 ObjType "ControlJob", EP07). 반환값이 null이면 수락(S14F10 OBJACK 0).</summary>
        public event Func<CtrlJobRequest, JobError> ControlJobCreateRequested;

        /// <summary>S14F10 OBJACK 0을 보낸 뒤. 인수: Control Job ID.</summary>
        public event Action<string> ControlJobCreated;

        /// <summary>장비 로그용 한 줄.</summary>
        public event Action<string> Logged;

        /// <summary>호스트와의 통신 · 제어 상태가 바뀌었을 때(화면 표시용).</summary>
        public event Action StateChanged;

        public CommunicationState CommState => (CommunicationState)_proxy.GetCommState();

        public ControlState ControlState => (ControlState)_proxy.GetControlState();

        /// <summary>
        /// IronGEM에 연결합니다. 이벤트는 Initialize를 부른 스레드(화면 스레드)로 들어오므로
        /// 반드시 이벤트를 먼저 등록하고 Initialize를 부릅니다.
        /// </summary>
        public int Connect(string ip = "127.0.0.1", int port = 5001)
        {
            _proxy.GEMReqChangeECV += OnReqChangeEcv;
            _proxy.GEMUserMsgReceived += OnUserMsgReceived;          // EP05: S2F41 · EP06: S3F17 · EP07: S16F11 · S14F9
            _proxy.GEMCommStateChanged += _ => StateChanged?.Invoke();
            _proxy.GEMControlStateChanged += _ => StateChanged?.Invoke();
            _proxy.GEMConnectStateChanged += _ => StateChanged?.Invoke();

            var result = _proxy.Initialize(ip, port);
            if (result != IronGEMProxy.SUCCESS)
            {
                return result;
            }

            // IronGEM 서비스가 꺼져 있으면 켭니다(이미 켜져 있으면 아무 일도 하지 않음).
            return _proxy.Start();
        }

        /// <summary>챔버 값을 SV로 올립니다. 화면 타이머에서 0.5초마다 부릅니다.</summary>
        public async Task PublishAsync(Chamber chamber)
        {
            if (!await _gate.WaitAsync(0))
            {
                return; // 앞의 요청이나 이벤트 보고가 진행 중이면 이번 주기는 건너뜀
            }
            try
            {
                var result = await SetChamberValuesAsync(chamber);
                var wasLinked = Linked;
                Linked = result == IronGEMProxy.SUCCESS;
                if (Linked && !wasLinked)
                {
                    await SyncSetpointAsync(chamber.Setpoint);
                }
                if (Linked && PlcTemperature)
                {
                    await ReadPlcTemperatureAsync(chamber);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// 이벤트를 알립니다. 순서가 중요합니다: ① 이벤트에 실릴 값(SV · DVVAL)을 먼저 올리고 ② SetEvent.
        /// IronGEM은 SetEvent를 받은 순간 자기가 들고 있는 값으로 S6F11을 만듭니다.
        /// 호스트가 이 이벤트를 켜 두지 않았으면(S2F37) IronGEM은 S6F11을 보내지 않습니다 — 그래도 반환값은 0입니다.
        /// </summary>
        public async Task<int> ReportEventAsync(Chamber chamber, int ceid, IDictionary<int, string> dataValues = null)
        {
            await _gate.WaitAsync();
            try
            {
                var result = await SetChamberValuesAsync(chamber, dataValues);
                if (result != IronGEMProxy.SUCCESS)
                {
                    return result;
                }
                return await _proxy.SetEventAsync(ceid);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>알람 발생(SetAlarm) / 해제(ClearAlarm). 호스트가 S5F3으로 꺼 두었으면 IronGEM은 S5F1을 보내지 않습니다.</summary>
        public Task<int> SetAlarmAsync(int alid, bool set)
            => set ? _proxy.SetAlarmAsync(alid) : _proxy.ClearAlarmAsync(alid);

        /// <summary>
        /// EP08: IronGEM이 IronServer에서 받아 둔 1001 값을 읽습니다. 장비 프로그램은 PLC와 직접 통신하지 않습니다.
        /// 값이 비어 있으면 IronGEM이 아직 태그 값을 못 받은 것 — ClientID · Value(태그 이름) · IronServer를 확인합니다.
        /// </summary>
        private async Task ReadPlcTemperatureAsync(Chamber chamber)
        {
            var (code, value) = await _proxy.GetVariableAsync(SV_ChamberTemp);
            string problem = null;
            if (code != IronGEMProxy.SUCCESS)
            {
                problem = $"1001 읽기 실패 (코드 {code})";
            }
            else if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var temperature))
            {
                problem = string.IsNullOrEmpty(value)
                    ? "IronGEM에 1001 값이 아직 없습니다 — IronStudio ClientID 1 · Value(태그 이름) · IronServer 실행을 확인하세요"
                    : $"1001 값 '{value}'이 숫자가 아닙니다 — ClientID가 None이면 Value 칸의 글자가 그대로 값이 됩니다";
            }
            else
            {
                chamber.SetMeasuredTemperature(temperature);
            }

            if (problem != _lastPlcProblem)
            {
                _lastPlcProblem = problem;
                PlcTemperatureProblem?.Invoke(problem);
            }
        }

        // 장비 값 → SV. 값은 문자열로 넘기고, 형식(F4 · U1 · U4)은 IronStudio에 정한 대로 IronGEM이 맞춥니다.
        // 새 SV를 올리려면 IronStudio에 VID를 만들고 여기에 한 줄을 더합니다.
        private Task<int> SetChamberValuesAsync(Chamber chamber, IDictionary<int, string> extra = null)
        {
            var inv = CultureInfo.InvariantCulture;
            var values = new Dictionary<int, string>
            {
                [SV_ChamberPressure] = chamber.Pressure.ToString("0.00", inv),
                [SV_ProcessState] = chamber.ProcessState.ToString(inv),
                [SV_ProcessCount] = chamber.ProcessCount.ToString(inv),   // EP05: 새 SV 1004
            };
            if (!PlcTemperature)
            {
                values[SV_ChamberTemp] = chamber.Temperature.ToString("0.0", inv);   // EP08: PLC가 주인이면 올리지 않음
            }
            if (extra != null)
            {
                foreach (var kv in extra)
                {
                    values[kv.Key] = kv.Value;
                }
            }
            return _proxy.SetVariableAsync(new List<int>(values.Keys), new List<string>(values.Values));
        }

        /// <summary>
        /// 설정 온도의 주인은 장비입니다. IronGEM과 통하기 시작하면(처음 연결 · IronGEM 재시작 뒤)
        /// 장비의 설정 온도를 ECV 2001에 맞춰 둡니다. IronGEM은 이 값을 Default 열에 저장하므로
        /// 리허설에서 바꿔 둔 값이 남아 있어도 DemoEtcher를 켜면 60으로 돌아옵니다.
        /// </summary>
        public async Task SyncSetpointAsync(double setpoint)
        {
            var value = setpoint.ToString("0.###", CultureInfo.InvariantCulture);
            var result = await _proxy.SetECVChangeAsync(ECV_TempSetpoint, value);
            SetpointSynced?.Invoke(value, result);
        }

        /// <summary>SyncSetpointAsync 결과(값 · 반환 코드) — 장비 로그용.</summary>
        public event Action<string, int> SetpointSynced;

        // 호스트 S2F15 → IronGEM(ECID · 범위 검사 통과) → 여기 → 반환값이 S2F16 EAC
        private int OnReqChangeEcv(List<int> ecidList, List<string> valueList)
        {
            for (var i = 0; i < ecidList.Count; i++)
            {
                var eac = EcvChangeRequested?.Invoke(ecidList[i], valueList[i]) ?? 0;
                if (eac != 0)
                {
                    return eac; // 하나라도 거절하면 전체 거절
                }
            }
            return 0;
        }

        // ---- 원격 명령 S2F41 (EP05) -----------------------------------------------
        // 호스트 S2F41 → IronGEM(형식만 검사하고 장비로 넘김) → GEMUserMsgReceived(2, 41)
        // → 받은 메시지를 GetNextItem으로 차례로 읽음 → 판단 → S2F42를 직접 만들어 SendUserMsg.
        // 장비 프로그램이 켜져 있지 않으면 IronGEM이 대신 HCACK 2(지금은 할 수 없음)로 답합니다.
        private void OnUserMsgReceived(int stream, int function)
        {
            if (stream == 3 && function == 17)
            {
                OnCarrierAction();   // EP06: S3F17 — IronStudio에서 사용자 정의 메시지로 등록해야 여기로 옵니다
                return;
            }
            if (stream == 16 && function == 11)
            {
                OnProcessJobCreate(); // EP07: S16F11 — 사용자 정의로 다시 등록해야 여기로 옵니다(config/ep07.md)
                return;
            }
            if (stream == 14 && function == 9)
            {
                OnCreateObject();     // EP07: S14F9 — 사용자 정의로 다시 등록해야 여기로 옵니다
                return;
            }
            if (stream != 2 || function != 41)
            {
                Logged?.Invoke($"S{stream}F{function} 받음 — 이 장비는 처리하지 않습니다");
                return;
            }

            // S2F41 <L [2] <A RCMD> <L [n] <L [2] <A CPNAME> <A CPVAL>> …>>
            // GetNextItem은 메시지를 앞에서부터 한 항목씩 돌려줍니다. 리스트(L)의 Value는 '항목 수'입니다.
            _proxy.GetNextItem();                          // L [2]
            var rcmd = _proxy.GetNextItem()?.Value ?? "";  // RCMD
            var count = int.Parse(_proxy.GetNextItem()?.Value ?? "0", CultureInfo.InvariantCulture); // L [n]
            var parameters = new List<KeyValuePair<string, string>>();
            for (var i = 0; i < count; i++)
            {
                _proxy.GetNextItem();                      // L [2]
                var name = _proxy.GetNextItem()?.Value ?? "";
                var value = _proxy.GetNextItem()?.Value ?? "";
                parameters.Add(new KeyValuePair<string, string>(name, value));
            }

            var hcack = RemoteCommandReceived?.Invoke(rcmd, parameters) ?? HCACK_InvalidCommand;
            var result = SendS2F42(hcack);
            Logged?.Invoke($"S2F41 RCMD '{rcmd}' → S2F42 HCACK {hcack} ({HcackText(hcack)}) 보냄 (결과 {result})");

            if (result == IronGEMProxy.SUCCESS && (hcack == HCACK_Done || hcack == HCACK_WillComplete))
            {
                CommandAccepted?.Invoke(rcmd, hcack); // 응답을 먼저 보내고, 동작은 그다음에
            }
        }

        // S2F42 <L [2] <B HCACK> <L [0]>> — 파라미터 오류가 없으면 CP 목록은 비웁니다.
        private int SendS2F42(int hcack)
        {
            _proxy.MakeMsg(2, 42);
            using (_proxy.BeginListScope())
            {
                // BIN 값은 16진수 두 자리로 적습니다("04"). "4"처럼 한 자리면 IronGEM 형식 검사에서 떨어집니다.
                _proxy.AddItem("HCACK", hcack.ToString("X2", CultureInfo.InvariantCulture), SecsFormat.BINARY);
                using (_proxy.BeginListScope())
                {
                }
            }
            return _proxy.SendUserMsg(2, 42);
        }

        public static string HcackText(int hcack) => hcack switch
        {
            HCACK_Done => "수행했음",
            HCACK_InvalidCommand => "없는 명령",
            HCACK_CannotNow => "지금은 할 수 없음",
            HCACK_InvalidParameter => "파라미터 오류",
            HCACK_WillComplete => "받았음 · 끝나면 이벤트로 알림",
            _ => "장비 고유 코드",
        };

        // ---- 캐리어 명령 S3F17 (EP06 · SEMI E87) ----------------------------------
        // IronGEM 기본 메시지 정의에는 S3(캐리어)가 없습니다. IronStudio SECS Message에서 S3F17 · S3F18을
        // '사용자 정의'로 등록하면 IronGEM이 형식만 검사하고 장비 프로그램으로 넘깁니다(config/ep06.md).
        // 캐리어 상태 모델은 장비 프로그램이 들고 있으므로, 받아들일지 판단하고 S3F18을 만드는 것도 장비 몫입니다.
        private void OnCarrierAction()
        {
            // S3F17 <L [5] <U2 DATAID> <A CARRIERACTION> <A CARRIERID> <U1 PTN> <L [n] <L [2] <A CATTRID> CATTRDATA>…>>
            _proxy.GetNextItem();                                   // L [5]
            _proxy.GetNextItem();                                   // DATAID
            var action = _proxy.GetNextItem()?.Value ?? "";         // CARRIERACTION
            var carrierId = (_proxy.GetNextItem()?.Value ?? "").Trim(); // CARRIERID
            int.TryParse(_proxy.GetNextItem()?.Value ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out var ptn); // PTN
            // 이 장비는 캐리어 속성(CATTRID)을 쓰지 않습니다 — 목록은 읽지 않고 둡니다.

            var reply = CarrierActionReceived?.Invoke(action, carrierId, ptn) ?? new CarrierReply(CAACK_InvalidCommand, "");
            var result = SendS3F18(reply);
            Logged?.Invoke($"S3F17 {action} · {carrierId} · 포트 {ptn} → S3F18 CAACK {reply.Caack} ({CaackText(reply.Caack)}) 보냄 (결과 {result})");

            if (result == IronGEMProxy.SUCCESS && reply.Caack == CAACK_Done)
            {
                CarrierActionAccepted?.Invoke(action, ptn); // 응답을 먼저 보내고, 상태 전이 · 이벤트는 그다음에
            }
        }

        // S3F18 <L [2] <U1 CAACK> <L [n] <L [2] <U2 ERRCODE> <A ERRTEXT>>>> — 수락이면 오류 목록은 비웁니다.
        private int SendS3F18(CarrierReply reply)
        {
            _proxy.MakeMsg(3, 18);
            using (_proxy.BeginListScope())
            {
                _proxy.AddItem("CAACK", reply.Caack.ToString(CultureInfo.InvariantCulture), SecsFormat.U1);
                using (_proxy.BeginListScope())
                {
                    if (reply.Caack != CAACK_Done && reply.Caack != CAACK_WillComplete && !string.IsNullOrEmpty(reply.ErrorText))
                    {
                        using (_proxy.BeginListScope())
                        {
                            _proxy.AddItem("ERRCODE", reply.Caack.ToString(CultureInfo.InvariantCulture), SecsFormat.U2);
                            _proxy.AddItem("ERRTEXT", reply.ErrorText, SecsFormat.ASCII);
                        }
                    }
                }
            }
            return _proxy.SendUserMsg(3, 18);
        }

        /// <summary>
        /// 캐리어 이벤트를 알립니다(EP06). 이벤트에 실을 값 — 포트 · 캐리어 ID · 슬롯맵 — 을 DVVAL로 먼저 올리고 SetEvent.
        /// 포트 두 개가 같은 DVVAL을 쓰므로, 두 포트의 이벤트가 섞이지 않게 _gate 안에서 '값 → 이벤트'를 한 번에 합니다.
        /// </summary>
        public Task<int> ReportCarrierEventAsync(Chamber chamber, LoadPort port, int ceid)
        {
            var dv = new Dictionary<int, string>
            {
                [DV_PortID] = port.PortId.ToString(CultureInfo.InvariantCulture),
                [DV_CarrierID] = port.CarrierId,
                [DV_SlotMap] = port.SlotMap,
            };
            return ReportEventAsync(chamber, ceid, dv);
        }

        public static string CaackText(int caack) => caack switch
        {
            CAACK_Done => "수행했음",
            CAACK_InvalidCommand => "없는 명령",
            CAACK_CannotNow => "지금은 할 수 없음",
            CAACK_InvalidData => "데이터 오류",
            CAACK_WillComplete => "받았음 · 끝나면 이벤트로 알림",
            CAACK_InvalidState => "지금 상태에서는 할 수 없음",
            _ => "장비 고유 코드",
        };

        // ---- Process Job S16F11 (EP07 · SEMI E40) ----------------------------------
        // IronGEM 기본 정의에도 S16F11이 있지만, 그대로 두면 IronGEM이 장비에 묻지 않고 답해 버립니다.
        // 잡의 상태 모델은 장비가 들고 있어야 하므로, IronStudio에서 사용자 정의로 다시 등록해 여기로 받습니다.
        private void OnProcessJobCreate()
        {
            // S16F11 <L [7] <U2 DATAID> <A PRJOBID> <B MF>
            //               <L [n] <L [2] <A CARRIERID> <L [m] <U1 SLOTID>…>>…>       자재: 캐리어와 슬롯
            //               <L [3] <U1 PRRECIPEMETHOD> <A RCPSPEC> <L [k] <L [2] RCPPARNM RCPPARVAL>…>>
            //               <BOOLEAN PRPROCESSSTART> <L [p] <U4 PRPAUSEEVENT>…>>
            var req = new PrJobRequest();
            _proxy.GetNextItem();                                   // L [7]
            _proxy.GetNextItem();                                   // DATAID
            req.Id = Text(_proxy.GetNextItem()?.Value);                    // PRJOBID
            req.Mf = Number(_proxy.GetNextItem()?.Value);                  // MF (13 = 캐리어 단위)
            var carriers = Count(_proxy.GetNextItem()?.Value);             // L [n] 자재 목록
            for (var i = 0; i < carriers; i++)
            {
                _proxy.GetNextItem();                               // L [2]
                req.Carriers.Add(Text(_proxy.GetNextItem()?.Value));       // CARRIERID
                var slots = Count(_proxy.GetNextItem()?.Value);            // L [m]
                for (var j = 0; j < slots; j++)
                {
                    req.Slots.Add(Number(_proxy.GetNextItem()?.Value));    // SLOTID
                }
            }
            _proxy.GetNextItem();                                   // L [3] 레시피
            req.RecipeMethod = Number(_proxy.GetNextItem()?.Value);        // PRRECIPEMETHOD (1 = 레시피만)
            req.Recipe = Text(_proxy.GetNextItem()?.Value);                // RCPSPEC
            var parameters = Count(_proxy.GetNextItem()?.Value);           // L [k] 레시피 변수 — 이 장비는 쓰지 않음
            for (var i = 0; i < parameters; i++)
            {
                _proxy.GetNextItem();                               // L [2]
                _proxy.GetNextItem();                               // RCPPARNM
                _proxy.GetNextItem();                               // RCPPARVAL
            }
            req.AutoStart = Bool(_proxy.GetNextItem()?.Value);             // PRPROCESSSTART
            // 마지막 PRPAUSEEVENT 목록은 읽지 않습니다(이 장비는 PAUSE를 다루지 않음).

            var error = ProcessJobCreateRequested != null
                ? ProcessJobCreateRequested(req)
                : new JobError(JobQueue.ERR_InvalidForCurrentState, "not ready");
            var result = SendS16F12(req.Id, error);
            Logged?.Invoke(error == null
                ? $"S16F11 Process Job '{req.Id}' → S16F12 ACKA TRUE 보냄 (결과 {result})"
                : $"S16F11 Process Job '{req.Id}' → S16F12 ACKA FALSE · ERRCODE {error.Code} '{error.Text}' 보냄 (결과 {result})");

            if (result == IronGEMProxy.SUCCESS && error == null)
            {
                ProcessJobCreated?.Invoke(req.Id);   // 응답을 먼저 보내고, 이벤트는 그다음에
            }
        }

        // S16F12 <L [2] <A PRJOBID> <L [2] <BOOLEAN ACKA> <L [n] <L [2] <U2 ERRCODE> <A ERRTEXT>>>>>
        private int SendS16F12(string prJobId, JobError error)
        {
            _proxy.MakeMsg(16, 12);
            using (_proxy.BeginListScope())
            {
                _proxy.AddItem("PRJOBID", prJobId ?? string.Empty, SecsFormat.ASCII);
                using (_proxy.BeginListScope())
                {
                    _proxy.AddItem("ACKA", error == null, SecsFormat.BOOLEAN);
                    AddErrors(error);
                }
            }
            return _proxy.SendUserMsg(16, 12);
        }

        // ---- Control Job S14F9 (EP07 · SEMI E94) ----------------------------------
        // S14F9는 '객체 만들기' 메시지입니다. OBJTYPE이 "ControlJob"이면 Control Job을 만듭니다.
        private void OnCreateObject()
        {
            // S14F9 <L [3] <A OBJSPEC> <A OBJTYPE> <L [n] <L [2] <A ATTRID> ATTRDATA>…>>
            var req = new CtrlJobRequest();
            _proxy.GetNextItem();                                   // L [3]
            var objSpec = Text(_proxy.GetNextItem()?.Value);               // OBJSPEC
            req.ObjType = Text(_proxy.GetNextItem()?.Value);               // OBJTYPE
            var attributes = Count(_proxy.GetNextItem()?.Value);           // L [n]
            for (var i = 0; i < attributes && req.ParseError == null; i++)
            {
                _proxy.GetNextItem();                               // L [2]
                var attr = Text(_proxy.GetNextItem()?.Value);              // ATTRID — ATTRDATA의 모양은 ATTRID마다 다릅니다
                switch (attr)
                {
                    case "ObjID":
                        req.Id = Text(_proxy.GetNextItem()?.Value);
                        break;
                    case "ProcessingCtrlSpec":                      // <L [n] <L [3] <A PRJOBID> <L PRCTRLRULE> <L PROUTPUTRULE>>…>
                        var jobs = Count(_proxy.GetNextItem()?.Value);
                        for (var j = 0; j < jobs && req.ParseError == null; j++)
                        {
                            _proxy.GetNextItem();                   // L [3]
                            req.PrJobIds.Add(Text(_proxy.GetNextItem()?.Value));
                            if (Count(_proxy.GetNextItem()?.Value) != 0 || Count(_proxy.GetNextItem()?.Value) != 0)
                            {
                                req.ParseError = new JobError(JobQueue.ERR_InvalidAttributeValue, "PRCTRLRULE not supported");
                            }
                        }
                        break;
                    case "CarrierInputSpec":                        // <L [n] <A CARRIERID>…>
                        var carriers = Count(_proxy.GetNextItem()?.Value);
                        for (var j = 0; j < carriers; j++)
                        {
                            req.Carriers.Add(Text(_proxy.GetNextItem()?.Value));
                        }
                        break;
                    case "MtrlOutSpec":                             // <L [n] …> 처리 뒤 내보낼 곳 — 이 장비는 꺼낸 자리로 되돌리므로 빈 목록만 받습니다
                        if (Count(_proxy.GetNextItem()?.Value) != 0)
                        {
                            req.ParseError = new JobError(JobQueue.ERR_InvalidAttributeValue, "MtrlOutSpec not supported");
                        }
                        break;
                    case "ProcessOrderMgmt":                        // <U1> 1 도착 순서 · 2 최적화 · 3 목록 순서
                        req.OrderMgmt = Number(_proxy.GetNextItem()?.Value);
                        break;
                    case "StartMethod":                             // <BOOLEAN> TRUE = 자동 시작
                        req.AutoStart = Bool(_proxy.GetNextItem()?.Value);
                        break;
                    default:
                        // 모르는 속성은 값의 모양을 알 수 없으므로 여기서 읽기를 멈추고 거절합니다.
                        req.ParseError = new JobError(4, $"unknown ATTRID {attr}"); // E5 ERRCODE 4 = 모르는 속성 이름
                        break;
                }
            }

            var error = req.ParseError
                ?? (req.ObjType != "ControlJob" ? new JobError(2, $"OBJTYPE {req.ObjType} not supported") : null) // E5 ERRCODE 2 = 모르는 객체 종류
                ?? ControlJobCreateRequested?.Invoke(req);
            if (error == null && ControlJobCreateRequested == null)
            {
                error = new JobError(JobQueue.ERR_InvalidForCurrentState, "not ready");
            }
            var result = SendS14F10(objSpec, error);
            Logged?.Invoke(error == null
                ? $"S14F9 Control Job '{req.Id}' → S14F10 OBJACK 0 보냄 (결과 {result})"
                : $"S14F9 {req.ObjType} '{req.Id}' → S14F10 OBJACK 1 · ERRCODE {error.Code} '{error.Text}' 보냄 (결과 {result})");

            if (result == IronGEMProxy.SUCCESS && error == null)
            {
                ControlJobCreated?.Invoke(req.Id);
            }
        }

        // S14F10 <L [3] <A OBJSPEC> <L [0]> <L [2] <U1 OBJACK> <L [n] <L [2] <U2 ERRCODE> <A ERRTEXT>>>>>
        private int SendS14F10(string objSpec, JobError error)
        {
            _proxy.MakeMsg(14, 10);
            using (_proxy.BeginListScope())
            {
                _proxy.AddItem("OBJSPEC", objSpec ?? string.Empty, SecsFormat.ASCII);
                using (_proxy.BeginListScope())
                {
                    // 만든 객체의 속성 목록 — 이 장비는 비워 둡니다.
                }
                using (_proxy.BeginListScope())
                {
                    _proxy.AddItem("OBJACK", error == null ? "0" : "1", SecsFormat.U1);
                    AddErrors(error);
                }
            }
            return _proxy.SendUserMsg(14, 10);
        }

        // <L [n] <L [2] <U2 ERRCODE> <A ERRTEXT>>> — 수락이면 비움
        private void AddErrors(JobError error)
        {
            using (_proxy.BeginListScope())
            {
                if (error != null)
                {
                    using (_proxy.BeginListScope())
                    {
                        _proxy.AddItem("ERRCODE", error.Code.ToString(CultureInfo.InvariantCulture), SecsFormat.U2);
                        _proxy.AddItem("ERRTEXT", error.Text, SecsFormat.ASCII);
                    }
                }
            }
        }

        /// <summary>
        /// 잡 이벤트를 알립니다(EP07). Process Job ID · Control Job ID · 끝낸 웨이퍼 수를 DVVAL로 먼저 올리고 SetEvent.
        /// </summary>
        public Task<int> ReportJobEventAsync(Chamber chamber, int ceid, string prJobId, string ctrlJobId, int wafersDone)
        {
            var dv = new Dictionary<int, string>
            {
                [DV_PRJobID] = prJobId ?? string.Empty,
                [DV_CtrlJobID] = ctrlJobId ?? string.Empty,
                [DV_WafersDone] = wafersDone.ToString(CultureInfo.InvariantCulture),
            };
            return ReportEventAsync(chamber, ceid, dv);
        }

        // GetNextItem()?.Value를 읽는 작은 도우미 — 리스트(L)의 Value는 항목 수입니다.
        private static string Text(string value) => (value ?? string.Empty).Trim();

        private static int Count(string value) => Number(value);

        private static int Number(string value)
        {
            var text = Text(value);
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            {
                return n;
            }
            // BIN은 16진수 두 자리로 올 수 있습니다("0D" = 13).
            return int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n) ? n : 0;
        }

        private static bool Bool(string value)
        {
            var text = Text(value).ToUpperInvariant();
            return text == "TRUE" || text == "T" || text == "1" || text == "01";
        }

        // 창을 닫을 때 Stop()을 부르지 않습니다 — Stop()은 IronGEM의 호스트 통신 서비스까지 멈춥니다.
    }

    /// <summary>S16F11에서 읽은 Process Job 요청(EP07).</summary>
    public sealed class PrJobRequest
    {
        public string Id { get; set; } = string.Empty;

        /// <summary>MF — 13 = 캐리어 단위 자재</summary>
        public int Mf { get; set; }

        public List<string> Carriers { get; } = new List<string>();

        public List<int> Slots { get; } = new List<int>();

        /// <summary>PRRECIPEMETHOD — 1 = 레시피만(변수 없음)</summary>
        public int RecipeMethod { get; set; }

        public string Recipe { get; set; } = string.Empty;

        /// <summary>PRPROCESSSTART — TRUE면 준비가 끝나는 대로 시작</summary>
        public bool AutoStart { get; set; }
    }

    /// <summary>S14F9에서 읽은 Control Job 요청(EP07).</summary>
    public sealed class CtrlJobRequest
    {
        public string ObjType { get; set; } = string.Empty;

        public string Id { get; set; } = string.Empty;

        public List<string> PrJobIds { get; } = new List<string>();

        public List<string> Carriers { get; } = new List<string>();

        public int OrderMgmt { get; set; }

        /// <summary>StartMethod — TRUE면 자동 시작(호스트의 시작 명령 S16F27 없이)</summary>
        public bool AutoStart { get; set; }

        /// <summary>읽다가 모르는 내용을 만나면 여기에 거절 이유</summary>
        public JobError ParseError { get; set; }
    }

    /// <summary>S3F18에 담을 응답: CAACK과 (거절일 때) 오류 설명.</summary>
    public sealed class CarrierReply
    {
        public CarrierReply(int caack, string errorText)
        {
            Caack = caack;
            ErrorText = errorText ?? string.Empty;
        }

        public int Caack { get; }

        public string ErrorText { get; }
    }
}
