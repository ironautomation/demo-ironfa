using System;
using System.Collections.Generic;
using System.Linq;

namespace DemoEtcher
{
    /// <summary>
    /// Process Job — SEMI E40 (EP07). '어떤 캐리어의 어떤 슬롯을 어떤 레시피로'.
    /// 호스트가 S16F11로 만들고, 장비가 상태를 바꾸며 이벤트로 알립니다.
    /// 이 클래스는 IronGEM을 모릅니다 — 상태 모델의 주인은 장비 프로그램입니다(EP06 LoadPort와 같은 원칙).
    /// 상태: QUEUED → SETTING UP → (WAITING FOR START) → PROCESSING → PROCESS COMPLETE
    /// 이 장비는 PRPROCESSSTART = TRUE(자동 시작)만 받으므로 WAITING FOR START는 거치지 않습니다.
    /// </summary>
    public sealed class ProcessJob
    {
        public ProcessJob(string id, string carrierId, IReadOnlyList<int> slots, string recipe)
        {
            Id = id;
            CarrierId = carrierId;
            Slots = slots;
            Recipe = recipe;
        }

        /// <summary>PRJOBID → DVVAL 1301</summary>
        public string Id { get; }

        /// <summary>처리할 자재가 든 캐리어</summary>
        public string CarrierId { get; }

        /// <summary>처리할 슬롯 번호(1 ~ 25)</summary>
        public IReadOnlyList<int> Slots { get; }

        /// <summary>레시피 이름(RCPSPEC)</summary>
        public string Recipe { get; }

        public ProcessJobState State { get; private set; } = ProcessJobState.Queued;

        /// <summary>끝낸 웨이퍼 수 → DVVAL 1303</summary>
        public int Done { get; private set; }

        public bool SettingUp()
        {
            if (State != ProcessJobState.Queued)
            {
                return false;
            }
            State = ProcessJobState.SettingUp;
            return true;
        }

        public bool StartProcessing()
        {
            if (State != ProcessJobState.SettingUp)
            {
                return false;
            }
            State = ProcessJobState.Processing;
            return true;
        }

        public void WaferDone() => Done++;

        public bool Complete()
        {
            if (State != ProcessJobState.Processing)
            {
                return false;
            }
            State = ProcessJobState.ProcessComplete;
            return true;
        }

        public static string Text(ProcessJobState s) => s switch
        {
            ProcessJobState.Queued => "QUEUED",
            ProcessJobState.SettingUp => "SETTING UP",
            ProcessJobState.WaitingForStart => "WAITING FOR START",
            ProcessJobState.Processing => "PROCESSING",
            ProcessJobState.ProcessComplete => "PROCESS COMPLETE",
            _ => s.ToString(),
        };
    }

    /// <summary>
    /// Control Job — SEMI E94 (EP07). Process Job 묶음과 처리 순서, 쓸 캐리어.
    /// 호스트가 S14F9(ObjType "ControlJob")로 만듭니다.
    /// 상태: QUEUED → SELECTED → EXECUTING → COMPLETED
    /// 이 장비는 StartMethod = TRUE(자동 시작)만 받으므로 SELECTED에서 기다리지 않고 바로 EXECUTING으로 갑니다.
    /// </summary>
    public sealed class ControlJob
    {
        public ControlJob(string id, IReadOnlyList<ProcessJob> jobs, IReadOnlyList<string> carriers)
        {
            Id = id;
            Jobs = jobs;
            Carriers = carriers;
        }

        /// <summary>ObjID → DVVAL 1302</summary>
        public string Id { get; }

        /// <summary>ProcessingCtrlSpec — 이 순서대로 처리합니다.</summary>
        public IReadOnlyList<ProcessJob> Jobs { get; }

        /// <summary>CarrierInputSpec — 이 잡이 쓸 캐리어</summary>
        public IReadOnlyList<string> Carriers { get; }

        public ControlJobState State { get; private set; } = ControlJobState.Queued;

        public bool Select()
        {
            if (State != ControlJobState.Queued)
            {
                return false;
            }
            State = ControlJobState.Selected;
            return true;
        }

        public bool Execute()
        {
            if (State != ControlJobState.Selected)
            {
                return false;
            }
            State = ControlJobState.Executing;
            return true;
        }

        public bool Complete()
        {
            if (State != ControlJobState.Executing || Jobs.Any(j => j.State != ProcessJobState.ProcessComplete))
            {
                return false;
            }
            State = ControlJobState.Completed;
            return true;
        }

        public static string Text(ControlJobState s) => s switch
        {
            ControlJobState.Queued => "QUEUED",
            ControlJobState.Selected => "SELECTED",
            ControlJobState.WaitingForStart => "WAITING FOR START",
            ControlJobState.Executing => "EXECUTING",
            ControlJobState.Paused => "PAUSED",
            ControlJobState.Completed => "COMPLETED",
            _ => s.ToString(),
        };
    }

    /// <summary>
    /// 장비가 들고 있는 잡 목록. '이 잡을 받아도 되는가'를 판단하는 곳 — 거절하면 이유(ERRCODE)를 돌려줍니다.
    /// ERRCODE 값은 SEMI E5 ERRCODE 표에서 골랐습니다.
    /// </summary>
    public sealed class JobQueue
    {
        // ---- ERRCODE (SEMI E5) — 이 장비가 쓰는 것만 ----------------------------
        public const int ERR_UnknownObjectInstance = 3;   // 없는 대상(캐리어 · Process Job)
        public const int ERR_InvalidAttributeValue = 7;   // 값이 잘못됨(빈 슬롯 · 지원하지 않는 옵션)
        public const int ERR_ObjectIdInUse = 11;          // 이미 있는 ID
        public const int ERR_InvalidForCurrentState = 17; // 지금 상태에서는 할 수 없음

        private readonly List<ProcessJob> _processJobs = new List<ProcessJob>();
        private readonly List<ControlJob> _controlJobs = new List<ControlJob>();

        public IReadOnlyList<ProcessJob> ProcessJobs => _processJobs;

        public IReadOnlyList<ControlJob> ControlJobs => _controlJobs;

        public ProcessJob FindProcessJob(string id) => _processJobs.FirstOrDefault(j => j.Id == id);

        /// <summary>
        /// S16F11 판단: 자재가 정말 장비 위에 있고, 처리할 준비가 됐는가.
        /// 받아들이면 QUEUED로 등록하고 null, 거절하면 (ERRCODE, 설명).
        /// </summary>
        public JobError TryCreateProcessJob(ProcessJob job, IReadOnlyList<LoadPort> ports)
        {
            if (string.IsNullOrWhiteSpace(job.Id))
            {
                return new JobError(ERR_InvalidAttributeValue, "empty PRJOBID");
            }
            if (FindProcessJob(job.Id) != null)
            {
                return new JobError(ERR_ObjectIdInUse, "PRJOBID in use");
            }
            var port = ports.FirstOrDefault(p => p.CarrierId == job.CarrierId && p.HasCarrier);
            if (port == null)
            {
                return new JobError(ERR_UnknownObjectInstance, $"carrier {job.CarrierId} not at equipment");
            }
            if (!port.Ready)
            {
                return new JobError(ERR_InvalidForCurrentState, $"carrier {job.CarrierId} not verified");
            }
            if (job.Slots.Count == 0)
            {
                return new JobError(ERR_InvalidAttributeValue, "no slot");
            }
            var empty = job.Slots.Where(s => s < 1 || s > LoadPort.Slots || port.SlotMap[s - 1] != '3').Select(s => (int?)s).FirstOrDefault();
            if (empty != null)
            {
                return new JobError(ERR_InvalidAttributeValue, $"no wafer in slot {empty}");
            }
            if (_processJobs.Any(j => j.CarrierId == job.CarrierId && j.Slots.Intersect(job.Slots).Any()))
            {
                return new JobError(ERR_InvalidAttributeValue, "slot already in another job");
            }
            _processJobs.Add(job);
            return null;
        }

        /// <summary>
        /// S14F9 판단: 묶을 Process Job이 모두 있고 아직 다른 Control Job에 들어 있지 않은가.
        /// 받아들이면 QUEUED로 등록하고 null.
        /// </summary>
        public JobError TryCreateControlJob(string id, IReadOnlyList<string> prJobIds, IReadOnlyList<string> carriers, out ControlJob created)
        {
            created = null;
            if (string.IsNullOrWhiteSpace(id))
            {
                return new JobError(ERR_InvalidAttributeValue, "empty ObjID");
            }
            if (_controlJobs.Any(c => c.Id == id))
            {
                return new JobError(ERR_ObjectIdInUse, "ObjID in use");
            }
            if (prJobIds.Count == 0)
            {
                return new JobError(ERR_InvalidAttributeValue, "no ProcessingCtrlSpec");
            }
            var jobs = new List<ProcessJob>();
            foreach (var pj in prJobIds)
            {
                var job = FindProcessJob(pj);
                if (job == null)
                {
                    return new JobError(ERR_UnknownObjectInstance, $"PRJOBID {pj} unknown");
                }
                if (job.State != ProcessJobState.Queued || _controlJobs.Any(c => c.Jobs.Contains(job)))
                {
                    return new JobError(ERR_InvalidForCurrentState, $"PRJOBID {pj} already in a control job");
                }
                jobs.Add(job);
            }
            created = new ControlJob(id, jobs, carriers);
            _controlJobs.Add(created);
            return null;
        }

        /// <summary>지금 실행 중(SELECTED · EXECUTING)인 Control Job — 이 장비는 하나씩 처리합니다.</summary>
        public ControlJob Active => _controlJobs.FirstOrDefault(c => c.State == ControlJobState.Selected || c.State == ControlJobState.Executing);

        /// <summary>끝난 잡은 목록에서 지웁니다(E40 · E94: 완료된 잡은 사라짐).</summary>
        public void Remove(ControlJob cj)
        {
            _controlJobs.Remove(cj);
            foreach (var pj in cj.Jobs)
            {
                _processJobs.Remove(pj);
            }
        }
    }

    /// <summary>S16F12 · S14F10에 담을 거절 이유.</summary>
    public sealed class JobError
    {
        public JobError(int code, string text)
        {
            Code = code;
            Text = text;
        }

        public int Code { get; }

        public string Text { get; }
    }

    public enum ProcessJobState
    {
        Queued,
        SettingUp,
        WaitingForStart,
        Processing,
        ProcessComplete,
    }

    public enum ControlJobState
    {
        Queued,
        Selected,
        WaitingForStart,
        Executing,
        Paused,
        Completed,
    }
}
