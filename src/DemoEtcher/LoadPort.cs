using System;
using System.Linq;

namespace DemoEtcher
{
    /// <summary>
    /// 로드포트 하나와 그 위의 캐리어(FOUP) — SEMI E87의 상태 모델 중 세 가지를 장비가 직접 들고 있습니다(EP06).
    ///   ① 로드포트 전송 상태(Load Port Transfer State): READY TO LOAD → TRANSFER BLOCKED → READY TO UNLOAD
    ///   ② 캐리어 ID 상태(Carrier ID Status): ID NOT READ → WAITING FOR HOST → ID VERIFICATION OK / FAILED
    ///   ③ 슬롯맵 상태(Slot Map Status): SLOT MAP NOT READ → WAITING FOR HOST → SLOT MAP VERIFICATION OK / FAILED
    /// 이 클래스는 IronGEM을 모릅니다. 상태를 바꾸고 '무슨 일이 있었는지'만 돌려주면,
    /// 이벤트를 올리는 일은 MainForm → EquipmentGem이 합니다. 상태 모델의 주인은 장비 프로그램입니다.
    /// </summary>
    public sealed class LoadPort
    {
        public LoadPort(int portId, int waferCount)
        {
            PortId = portId;
            WaferCount = waferCount;
        }

        /// <summary>포트 번호 PTN (1 · 2) → DVVAL 1201 PortID</summary>
        public int PortId { get; }

        /// <summary>이 포트에 올라오는 가상 FOUP의 웨이퍼 수(슬롯 1부터 채움).</summary>
        public int WaferCount { get; }

        /// <summary>매핑 때 슬롯 7을 이중 슬롯(4)으로 읽음 — 호스트가 슬롯맵을 거절하는 장면용.</summary>
        public bool DoubleSlotFault { get; set; }

        public TransferState Transfer { get; private set; } = TransferState.ReadyToLoad;

        public CarrierIdStatus IdStatus { get; private set; } = CarrierIdStatus.None;

        public SlotMapStatus MapStatus { get; private set; } = SlotMapStatus.None;

        /// <summary>읽은 캐리어 ID → DVVAL 1202 CarrierID. 읽기 전에는 빈 문자열.</summary>
        public string CarrierId { get; private set; } = string.Empty;

        /// <summary>FOUP 위의 RFID 태그에 적힌 ID(작업자가 올릴 때 정함). 장비는 '읽기'를 해야 CarrierId가 됩니다.</summary>
        public string TagId { get; private set; } = string.Empty;

        /// <summary>
        /// 읽은 슬롯맵 → DVVAL 1203 SlotMap. 슬롯 1 → 25 순서의 글자 25개.
        /// 1 = 비어 있음 · 3 = 정상(한 장) · 4 = 이중 슬롯 (SEMI E87 SlotStatus 값). 읽기 전에는 빈 문자열.
        /// 표준의 SlotMap은 U1 25개 리스트지만, 실습에서는 로그에서 한눈에 보이도록 글자로 보냅니다.
        /// </summary>
        public string SlotMap { get; private set; } = string.Empty;

        public const int Slots = 25;

        /// <summary>
        /// 처리 진행(EP07): 슬롯 1 → 25, 글자 하나가 슬롯 하나. '-' 아직 · 'P' 처리 중 · 'D' 처리 끝.
        /// 화면 표시용 — 호스트에게는 Process Job 이벤트로 알립니다.
        /// </summary>
        public string Progress => new string(_progress);

        private readonly char[] _progress = Enumerable.Repeat('-', Slots).ToArray();

        /// <summary>이 캐리어가 Process Job에 들어가 있음(EP07) — 잡이 끝날 때까지 취소 · 내보내기를 받지 않습니다.</summary>
        public bool InJob { get; set; }

        public void MarkSlot(int slot, char state)
        {
            if (slot >= 1 && slot <= Slots)
            {
                _progress[slot - 1] = state;
            }
        }

        /// <summary>캐리어가 올라와 있는지.</summary>
        public bool HasCarrier => Transfer != TransferState.ReadyToLoad;

        /// <summary>호스트를 기다리는 중인지(ID 또는 슬롯맵).</summary>
        public bool WaitingForHost => IdStatus == CarrierIdStatus.WaitingForHost || MapStatus == SlotMapStatus.WaitingForHost;

        /// <summary>지금 CancelCarrier를 받을 수 있는지(호스트를 기다리는 중이거나 확인이 끝난 상태).</summary>
        public bool CanCancel => Transfer == TransferState.TransferBlocked && !InJob && (WaitingForHost || Ready);

        /// <summary>ID와 슬롯맵이 모두 확인됨 — 다음은 Process Job(EP07).</summary>
        public bool Ready => MapStatus == SlotMapStatus.VerificationOk && Transfer == TransferState.TransferBlocked;

        // ---- 작업자(또는 OHT)가 하는 일 -------------------------------------------

        /// <summary>FOUP을 올림: READY TO LOAD → TRANSFER BLOCKED. ID는 아직 읽지 않음.</summary>
        public bool Place(string tagId)
        {
            if (Transfer != TransferState.ReadyToLoad)
            {
                return false;
            }
            TagId = (tagId ?? string.Empty).Trim();
            CarrierId = string.Empty;
            SlotMap = string.Empty;
            IdStatus = CarrierIdStatus.IdNotRead;
            MapStatus = SlotMapStatus.SlotMapNotRead;
            Transfer = TransferState.TransferBlocked;
            return true;
        }

        /// <summary>FOUP을 내림: READY TO UNLOAD → READY TO LOAD.</summary>
        public bool Remove()
        {
            if (Transfer != TransferState.ReadyToUnload)
            {
                return false;
            }
            TagId = string.Empty;
            CarrierId = string.Empty;
            SlotMap = string.Empty;
            InJob = false;
            for (var i = 0; i < Slots; i++)
            {
                _progress[i] = '-';
            }
            IdStatus = CarrierIdStatus.None;
            MapStatus = SlotMapStatus.None;
            Transfer = TransferState.ReadyToLoad;
            return true;
        }

        // ---- 장비가 스스로 하는 일 -------------------------------------------------

        /// <summary>ID 읽기: ID NOT READ → WAITING FOR HOST. 이 장비는 읽은 ID를 호스트에게 확인받습니다.</summary>
        public bool ReadId()
        {
            if (IdStatus != CarrierIdStatus.IdNotRead)
            {
                return false;
            }
            CarrierId = TagId;
            IdStatus = CarrierIdStatus.WaitingForHost;
            return true;
        }

        /// <summary>매핑(슬롯맵 읽기): SLOT MAP NOT READ → WAITING FOR HOST. ID가 확인된 뒤에만.</summary>
        public bool ReadSlotMap()
        {
            if (IdStatus != CarrierIdStatus.VerificationOk || MapStatus != SlotMapStatus.SlotMapNotRead)
            {
                return false;
            }
            var map = Enumerable.Range(1, Slots).Select(slot => slot <= WaferCount ? '3' : '1').ToArray();
            if (DoubleSlotFault)
            {
                map[6] = '4'; // 슬롯 7
            }
            SlotMap = new string(map);
            MapStatus = SlotMapStatus.WaitingForHost;
            return true;
        }

        /// <summary>캐리어를 내릴 수 있게 함(문 닫기 · 언도킹 끝): TRANSFER BLOCKED → READY TO UNLOAD.</summary>
        public bool MakeReadyToUnload()
        {
            if (Transfer != TransferState.TransferBlocked)
            {
                return false;
            }
            Transfer = TransferState.ReadyToUnload;
            return true;
        }

        // ---- 호스트가 시키는 일 (S3F17) --------------------------------------------

        /// <summary>
        /// S3F17 ProceedWithCarrier — 지금 호스트를 기다리는 쪽(ID 또는 슬롯맵)을 '확인 OK'로 넘깁니다.
        /// 기다리는 것이 없으면 Rejected.
        /// </summary>
        public CarrierStep Proceed()
        {
            if (IdStatus == CarrierIdStatus.WaitingForHost)
            {
                IdStatus = CarrierIdStatus.VerificationOk;
                return CarrierStep.IdVerified;
            }
            if (MapStatus == SlotMapStatus.WaitingForHost)
            {
                MapStatus = SlotMapStatus.VerificationOk;
                return CarrierStep.SlotMapVerified;
            }
            return CarrierStep.Rejected;
        }

        /// <summary>
        /// S3F17 CancelCarrier — 이 캐리어로는 일하지 않음. 기다리던 쪽을 FAILED로 두고 내보낼 준비를 합니다.
        /// 이미 확인이 끝난 캐리어(Process Job 전)도 취소할 수 있습니다. 매핑 중에는 받지 않습니다.
        /// </summary>
        public CarrierStep Cancel()
        {
            if (Transfer != TransferState.TransferBlocked || IdStatus == CarrierIdStatus.IdNotRead)
            {
                return CarrierStep.Rejected;
            }
            if (IdStatus == CarrierIdStatus.WaitingForHost)
            {
                IdStatus = CarrierIdStatus.VerificationFailed;
                return CarrierStep.IdFailed;
            }
            if (MapStatus == SlotMapStatus.WaitingForHost)
            {
                MapStatus = SlotMapStatus.VerificationFailed;
                return CarrierStep.SlotMapFailed;
            }
            if (IdStatus == CarrierIdStatus.VerificationOk && MapStatus == SlotMapStatus.VerificationOk)
            {
                return CarrierStep.Canceled;
            }
            return CarrierStep.Rejected;
        }

        // ---- 화면 표시용 이름 (SEMI E87 상태 이름) ----------------------------------

        public static string Text(TransferState s) => s switch
        {
            TransferState.ReadyToLoad => "READY TO LOAD",
            TransferState.TransferBlocked => "TRANSFER BLOCKED",
            TransferState.ReadyToUnload => "READY TO UNLOAD",
            _ => s.ToString(),
        };

        public static string Text(CarrierIdStatus s) => s switch
        {
            CarrierIdStatus.None => "-",
            CarrierIdStatus.IdNotRead => "ID NOT READ",
            CarrierIdStatus.WaitingForHost => "WAITING FOR HOST",
            CarrierIdStatus.VerificationOk => "ID VERIFICATION OK",
            CarrierIdStatus.VerificationFailed => "ID VERIFICATION FAILED",
            _ => s.ToString(),
        };

        public static string Text(SlotMapStatus s) => s switch
        {
            SlotMapStatus.None => "-",
            SlotMapStatus.SlotMapNotRead => "SLOT MAP NOT READ",
            SlotMapStatus.WaitingForHost => "WAITING FOR HOST",
            SlotMapStatus.VerificationOk => "SLOT MAP VERIFICATION OK",
            SlotMapStatus.VerificationFailed => "SLOT MAP VERIFICATION FAILED",
            _ => s.ToString(),
        };
    }

    public enum TransferState
    {
        ReadyToLoad,
        TransferBlocked,
        ReadyToUnload,
    }

    public enum CarrierIdStatus
    {
        None,
        IdNotRead,
        WaitingForHost,
        VerificationOk,
        VerificationFailed,
    }

    public enum SlotMapStatus
    {
        None,
        SlotMapNotRead,
        WaitingForHost,
        VerificationOk,
        VerificationFailed,
    }

    /// <summary>S3F17을 처리한 결과 — 어떤 이벤트를 올릴지 정합니다.</summary>
    public enum CarrierStep
    {
        Rejected,
        IdVerified,
        SlotMapVerified,
        IdFailed,
        SlotMapFailed,
        Canceled,
    }
}
