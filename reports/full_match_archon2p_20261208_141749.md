# Full Natural Match Telemetry Report (archon2p - coop_sniper_archon2p)

- **Timestamp**: 2026-12-08 14:37:21
- **Stop Reason**: Natural levelEnded=true (endStatus=2)
- **Match Progression**: Tick $(System.Collections.Hashtable.startTick) -> $(System.Collections.Hashtable.endTick) (Day $(System.Collections.Hashtable.endDay) / $(System.Collections.Hashtable.survivalDaysToWin) $(System.Collections.Hashtable.endHour)h)
- **Wall Duration / Avg TPS**: 1066.8s (68.2 TPS)
- **Outcome**: levelEnded=True, endStatus=2, aliveCC=0
- **Commands Injected**: unit=698, realBuild=557, forceBuild=95, undo=56, destroy=26, repair=138, train=458, cancelQ=114, garrison=30/28, tech=85, mayors=3, speed=62, pauses=19, mfTransfer=0, mfWonder=0

## Peer: full_archon2p_host
- Summary: Errors=105, MATCH=36, Resyncs=1, HardDesync=0, Mismatch=0, Transient=20, Proj=0, SoftAggro=1, SoftPos=0, IdDrift=1, ClientKills=33, AsyncAlign=0

### Reload & Resync Events (9)
| WallTime | GameDay | Tick | Log |
|---|---|---|---|
| 14:18:16.264 | ? | -1 | [14:18:16.264] [INFO] [v0.3.1] [T1] [CoopSessionManager] Exporting Host snapshot to C:\Users\wsh\Documents\My Games\They Are Billions\Saves\coop_host_snapshot.zxsav... |
| 14:18:16.743 | ? | -1 | [14:18:16.743] [INFO] [v0.3.1] [T1] [CoopSessionManager] Host starting symmetric reload of C:\Users\wsh\Documents\My Games\They Are Billions\Saves\coop_host_snapshot.zxsav (585,373 bytes) before broadcasting... |
| 14:18:22.875 | ? | -1 | [14:18:22.875] [INFO] [v0.3.1] [T1] [CoopSessionManager] Host symmetric snapshot reload finished at tick=0 (clientAck=False). |
| 14:18:22.876 | ? | -1 | [14:18:22.876] [INFO] [v0.3.1] [T1] [CoopSessionManager] Broadcasting Snapshot (585,373 bytes in 18 chunks, seed=-1527246530, idCounter=4611440910351525388)... |
| 14:21:31.502 | D04 12h | 8160 | [14:21:31.502] [WARN] [v0.3.1] [T1] [CoopSessionManager] L2 Auto-resync triggered after PosDrift(2) at Tick 8160 (MaxDelta=6.3128, NearD2=49, NearD5=679). |
| 14:21:31.621 | ? | -1 | [14:21:31.621] [INFO] [v0.3.1] [T1] [CoopSessionManager] Exporting Host snapshot to C:\Users\wsh\Documents\My Games\They Are Billions\Saves\coop_host_snapshot.zxsav... |
| 14:21:32.174 | ? | -1 | [14:21:32.174] [INFO] [v0.3.1] [T1] [CoopSessionManager] Host starting symmetric reload of C:\Users\wsh\Documents\My Games\They Are Billions\Saves\coop_host_snapshot.zxsav (1,092,747 bytes) before broadcasting... |
| 14:21:39.202 | ? | -1 | [14:21:39.202] [INFO] [v0.3.1] [T1] [CoopSessionManager] Host symmetric snapshot reload finished at tick=9107 (clientAck=False). |
| 14:21:39.202 | ? | -1 | [14:21:39.202] [INFO] [v0.3.1] [T1] [CoopSessionManager] Broadcasting Snapshot (1,092,747 bytes in 34 chunks, seed=-1527246530, idCounter=4611440910351525388)... |

### Drift Events (55)
| WallTime | GameDay | Tick | Category | Log |
|---|---|---|---|---|
| 14:19:34.793 | D01 08h | 2400 | TRANSIENT | [14:19:34.793] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 2400 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=1 econStreak=0/0 entityStreak=0). |
| 14:19:39.718 | D01 11h | 2640 | TRANSIENT | [14:19:39.718] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 2640 (Life=True Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=5 econStreak=0/0 entityStreak=0). |
| 14:19:45.833 | D01 15h | 2940 | TRANSIENT | [14:19:45.833] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 2940 (Life=True Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=10 econStreak=0/0 entityStreak=0). |
| 14:19:46.220 | ? | -1 | CLIENT_KILL | [14:19:46.220] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:19:49.699 | ? | -1 | CLIENT_KILL | [14:19:49.699] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/4 |
| 14:19:51.915 | D01 19h | 3240 | TRANSIENT | [14:19:51.915] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 3240 (Life=True Aggro=True Entity=True(d=16) Econ=True CoarseDiff=True streak=15 econStreak=0/0 entityStreak=0). |
| 14:19:52.992 | ? | -1 | CLIENT_KILL | [14:19:52.992] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/8 |
| 14:19:56.902 | ? | -1 | CLIENT_KILL | [14:19:56.902] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/2 |
| 14:19:58.074 | D01 23h | 3540 | TRANSIENT | [14:19:58.074] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 3540 (Life=True Aggro=True Entity=True(d=5) Econ=False CoarseDiff=True streak=20 econStreak=0/0 entityStreak=0). |
| 14:20:00.564 | ? | -1 | CLIENT_KILL | [14:20:00.564] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/2 |
| 14:20:03.648 | ? | -1 | CLIENT_KILL | [14:20:03.648] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/2 |
| 14:20:04.627 | D02 03h | 3840 | TRANSIENT | [14:20:04.627] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 3840 (Life=True Aggro=True Entity=True(d=8) Econ=False CoarseDiff=True streak=25 econStreak=0/0 entityStreak=0). |
| 14:20:06.785 | ? | -1 | CLIENT_KILL | [14:20:06.785] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=3/4 |
| 14:20:09.795 | ? | -1 | CLIENT_KILL | [14:20:09.795] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/2 |
| 14:20:11.025 | D02 07h | 4140 | TRANSIENT | [14:20:11.025] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 4140 (Life=True Aggro=True Entity=True(d=15) Econ=False CoarseDiff=True streak=30 econStreak=0/0 entityStreak=0). |
| 14:20:13.013 | ? | -1 | CLIENT_KILL | [14:20:13.013] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/3 |
| 14:20:16.124 | ? | -1 | CLIENT_KILL | [14:20:16.124] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/3 |
| 14:20:17.175 | D02 11h | 4440 | TRANSIENT | [14:20:17.175] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 4440 (Life=True Aggro=True Entity=True(d=12) Econ=False CoarseDiff=True streak=35 econStreak=0/0 entityStreak=0). |
| 14:20:19.132 | ? | -1 | CLIENT_KILL | [14:20:19.132] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/2 |
| 14:20:22.190 | ? | -1 | CLIENT_KILL | [14:20:22.190] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/4 |
| 14:20:23.349 | D02 15h | 4740 | TRANSIENT | [14:20:23.349] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 4740 (Life=True Aggro=True Entity=True(d=2) Econ=False CoarseDiff=True streak=40 econStreak=0/0 entityStreak=0). |
| 14:20:25.973 | ? | -1 | CLIENT_KILL | [14:20:25.973] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/2 |
| 14:20:29.011 | ? | -1 | CLIENT_KILL | [14:20:29.011] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/2 |
| 14:20:30.964 | D02 19h | 5040 | TRANSIENT | [14:20:30.964] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 5040 (Life=True Aggro=True Entity=True(d=5) Econ=False CoarseDiff=True streak=45 econStreak=0/0 entityStreak=0). |
| 14:20:32.193 | ? | -1 | CLIENT_KILL | [14:20:32.193] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:20:35.769 | ? | -1 | CLIENT_KILL | [14:20:35.769] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:20:37.006 | D02 23h | 5340 | TRANSIENT | [14:20:37.006] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 5340 (Life=True Aggro=True Entity=True(d=5) Econ=False CoarseDiff=True streak=50 econStreak=0/0 entityStreak=0). |
| 14:20:39.285 | ? | -1 | CLIENT_KILL | [14:20:39.285] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/2 |
| 14:20:42.557 | ? | -1 | CLIENT_KILL | [14:20:42.557] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/3 |
| 14:20:43.135 | D03 03h | 5640 | TRANSIENT | [14:20:43.135] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 5640 (Life=True Aggro=True Entity=True(d=5) Econ=False CoarseDiff=True streak=55 econStreak=0/0 entityStreak=0). |
| 14:20:45.632 | ? | -1 | CLIENT_KILL | [14:20:45.632] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/5 |
| 14:20:48.727 | D03 07h | 5940 | TRANSIENT | [14:20:48.727] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 5940 (Life=True Aggro=True Entity=True(d=4) Econ=False CoarseDiff=True streak=60 econStreak=0/0 entityStreak=0). |
| 14:20:48.727 | ? | -1 | CLIENT_KILL | [14:20:48.727] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/4 |
| 14:20:52.160 | ? | -1 | CLIENT_KILL | [14:20:52.160] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/3 |
| 14:20:54.513 | D03 11h | 6240 | TRANSIENT | [14:20:54.513] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 6240 (Life=True Aggro=True Entity=True(d=3) Econ=False CoarseDiff=True streak=65 econStreak=0/0 entityStreak=0). |
| 14:20:55.211 | ? | -1 | CLIENT_KILL | [14:20:55.211] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/2 |
| 14:20:58.339 | ? | -1 | CLIENT_KILL | [14:20:58.339] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/4 |
| 14:21:00.083 | D03 15h | 6540 | TRANSIENT | [14:21:00.083] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 6540 (Life=True Aggro=True Entity=True(d=8) Econ=False CoarseDiff=True streak=70 econStreak=0/0 entityStreak=0). |
| 14:21:01.722 | ? | -1 | CLIENT_KILL | [14:21:01.722] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:21:04.819 | ? | -1 | CLIENT_KILL | [14:21:04.819] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:21:05.645 | D03 19h | 6840 | TRANSIENT | [14:21:05.645] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 6840 (Life=True Aggro=True Entity=True(d=10) Econ=False CoarseDiff=True streak=75 econStreak=0/0 entityStreak=0). |
| 14:21:07.835 | ? | -1 | CLIENT_KILL | [14:21:07.835] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:21:10.935 | ? | -1 | CLIENT_KILL | [14:21:10.935] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:21:11.301 | D03 23h | 7140 | TRANSIENT | [14:21:11.301] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 7140 (Life=True Aggro=True Entity=True(d=3) Econ=False CoarseDiff=True streak=80 econStreak=0/0 entityStreak=0). |
| 14:21:14.685 | ? | -1 | CLIENT_KILL | [14:21:14.685] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/2 |
| 14:21:17.044 | D04 03h | 7440 | TRANSIENT | [14:21:17.044] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 7440 (Life=True Aggro=True Entity=True(d=5) Econ=False CoarseDiff=True streak=85 econStreak=0/0 entityStreak=0). |
| 14:21:17.826 | ? | -1 | CLIENT_KILL | [14:21:17.826] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:21:20.951 | ? | -1 | CLIENT_KILL | [14:21:20.951] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/8 |
| 14:21:22.823 | D04 07h | 7740 | TRANSIENT | [14:21:22.823] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 7740 (Life=True Aggro=True Entity=True(d=5) Econ=False CoarseDiff=True streak=90 econStreak=0/0 entityStreak=0). |
| 14:21:23.962 | ? | -1 | CLIENT_KILL | [14:21:23.962] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/3 |
| 14:21:27.397 | ? | -1 | CLIENT_KILL | [14:21:27.397] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/2 |
| 14:21:29.139 | D04 11h | 8040 | TRANSIENT | [14:21:29.139] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 8040 (Life=True Aggro=True Entity=True(d=3) Econ=False CoarseDiff=True streak=95 econStreak=0/0 entityStreak=0). |
| 14:21:30.648 | ? | -1 | CLIENT_KILL | [14:21:30.648] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/3 |
| 14:37:08.580 | D39 11h | 71940 | ID_DRIFT | [14:37:08.580] [WARN] [v0.3.1] [T1] [StateChecksum] ID COUNTER DRIFT at Tick 71940: Host=4611440910351525388, Client(2)=4611440910351525389, delta=-1 |
| 14:37:08.580 | D39 11h | 71940 | SOFT_AGGRO | [14:37:08.580] [WARN] [v0.3.1] [T1] [StateChecksum] SOFT AGGRO/POS DRIFT Client(2) at Tick 71940 (AggroCount=194/194; Life/Entity/Proj/Econ/Coarse MATCH, mode=async_align). |

### Errors (50)
- `[14:20:57.412] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=6410 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:21:06.753] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=6910 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:21:16.168] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=7409 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:21:25.911] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=7892 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:21:54.416] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=9545 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:03.214] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=10033 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:12.428] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=10532 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:21.377] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=10976 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:30.816] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=11484 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:39.757] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=11980 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:49.346] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=12524 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:58.000] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=12991 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:07.557] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=13529 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:16.568] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=14035 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:26.248] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=14621 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:34.960] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=15158 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:43.884] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=15711 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:52.598] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=16257 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:01.498] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=16819 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:10.645] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=17277 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:20.305] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=17781 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:29.347] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=18299 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:38.844] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=18790 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:48.687] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=19351 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:57.837] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=19868 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:06.784] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=20344 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:16.410] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=20868 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:25.110] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=21357 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:34.023] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=21842 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:42.522] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=22357 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:51.866] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=22914 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:00.555] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=23466 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:09.300] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=24035 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:18.307] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=24594 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:28.328] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=25206 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:37.259] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=25754 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:46.791] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=26279 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:55.588] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=26740 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:05.050] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=27260 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:14.220] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=27762 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:23.494] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=28302 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:32.156] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=28841 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:41.256] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=29376 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:50.048] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=29897 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:58.443] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=30405 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:07.970] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=30966 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:17.492] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=31493 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:26.749] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=31987 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:36.430] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=32528 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:45.744] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=33136 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`

## Peer: full_archon2p_client
- Summary: Errors=105, MATCH=0, Resyncs=0, HardDesync=0, Mismatch=0, Transient=0, Proj=0, SoftAggro=0, SoftPos=0, IdDrift=0, ClientKills=0, AsyncAlign=6

### Reload & Resync Events (4)
| WallTime | GameDay | Tick | Log |
|---|---|---|---|
| 14:18:22.908 | ? | -1 | [14:18:22.908] [INFO] [v0.3.1] [T1] [CoopSessionManager] Receiving Snapshot from Host (585,373 bytes, 18 chunks, seed=-1527246530, idCounter=4611440910351525388); buffered=0. |
| 14:18:30.904 | ? | -1 | [14:18:30.904] [INFO] [v0.3.1] [T1] [CoopSessionManager] Client finished loading snapshot at tick=0; sent SnapshotLoadedAck and waiting for SessionStart. hud=(0.0,0.0,2880.0x1800.0,anim=False,vis=True,style=AreaInPixels) intro=False(t0=0,vt=0) blurAnim=null rootBlur=0.000 isLoadSave=True unit=2.250 view={X=0,Y=0,Width=2880,Height=1800} screen={X=0,Y=0,Width=2880,Height=1800} cam=(214.3,231.0,83.7x52.3) scale=(34.43,34.43) fixedAR=null |
| 14:21:39.224 | ? | -1 | [14:21:39.224] [INFO] [v0.3.1] [T1] [CoopSessionManager] Receiving Snapshot from Host (1,092,747 bytes, 34 chunks, seed=-1527246530, idCounter=4611440910351525388); buffered=0. |
| 14:21:46.020 | ? | -1 | [14:21:46.020] [INFO] [v0.3.1] [T1] [CoopSessionManager] Client finished loading snapshot at tick=9107; sent SnapshotLoadedAck and waiting for SessionStart. hud=(0.0,0.0,2880.0x1800.0,anim=False,vis=True,style=AreaInPixels) intro=False(t0=0,vt=0) blurAnim=null rootBlur=0.000 isLoadSave=True unit=2.250 view={X=0,Y=0,Width=2880,Height=1800} screen={X=0,Y=0,Width=2880,Height=1800} cam=(214.3,231.0,83.7x52.3) scale=(34.43,34.43) fixedAR=null |

### Drift Events (7)
| WallTime | GameDay | Tick | Category | Log |
|---|---|---|---|---|
| 14:19:35.026 | D01 08h | 2400 | DRIFT_ONSET | [14:19:35.026] [INFO] [v0.3.1] [T1] [DriftOnset] First observed pos drift at Tick=2400: EntityId=8648577136740794394, Type=ZombieMediumB, Pos=(247.539,238.745), MaxDelta=0.3115, Drifted001=69, Rms=0.0954 |
| 14:19:49.816 | D01 17h | 3120 | ASYNC_ALIGN | [14:19:49.816] [INFO] [v0.3.1] [T1] [AsyncStructAlign] Tick=3120 built=0 destroyed=0 infAligned=1 |
| 14:19:52.228 | D01 19h | 3240 | ASYNC_ALIGN | [14:19:52.228] [INFO] [v0.3.1] [T1] [AsyncEconAlign] Tick=3240 applied deltas: Gold=+30 Wood=0 Stone=+3 Iron=0 Oil=0 Resv(F=0,W=0,E=0) |
| 14:19:57.108 | D01 22h | 3480 | ASYNC_ALIGN | [14:19:57.108] [INFO] [v0.3.1] [T1] [AsyncEconAlign] Tick=3480 applied deltas: Gold=-5 Wood=0 Stone=0 Iron=0 Oil=0 Resv(F=0,W=0,E=0) |
| 14:20:14.961 | D02 09h | 4320 | ASYNC_ALIGN | [14:20:14.961] [INFO] [v0.3.1] [T1] [AsyncEconAlign] Tick=4320 applied deltas: Gold=-5 Wood=0 Stone=0 Iron=0 Oil=0 Resv(F=0,W=0,E=0) |
| 14:20:33.593 | D02 20h | 5160 | ASYNC_ALIGN | [14:20:33.593] [INFO] [v0.3.1] [T1] [AsyncEconAlign] Tick=5160 applied deltas: Gold=-5 Wood=0 Stone=0 Iron=0 Oil=0 Resv(F=0,W=0,E=0) |
| 14:21:31.449 | D04 12h | 8160 | ASYNC_ALIGN | [14:21:31.449] [INFO] [v0.3.1] [T1] [AsyncEconAlign] Tick=8160 applied deltas: Gold=0 Wood=0 Stone=-49 Iron=-46 Oil=-50 Resv(F=0,W=0,E=0) |

### Errors (50)
- `[14:20:57.545] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=6410 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:21:06.850] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=6910 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:21:16.282] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=7409 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:21:26.057] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=7892 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:21:54.546] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=9545 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:03.347] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=10033 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:12.543] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=10532 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:21.491] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=10976 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:30.954] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=11484 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:39.870] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=11980 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:49.490] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=12524 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:22:58.153] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=12991 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:07.674] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=13529 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:16.694] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=14035 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:26.388] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=14621 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:35.102] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=15158 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:44.012] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=15711 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:23:52.708] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=16257 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:01.624] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=16819 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:10.771] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=17277 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:20.421] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=17781 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:29.475] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=18299 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:39.003] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=18790 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:48.829] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=19351 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:24:57.951] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=19868 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:06.914] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=20344 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:16.528] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=20868 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:25.254] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=21357 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:34.152] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=21842 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:42.645] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=22357 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:25:51.971] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=22914 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:00.690] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=23466 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:09.405] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=24035 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:18.444] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=24594 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:28.445] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=25206 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:37.369] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=25754 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:46.911] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=26279 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:26:55.726] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=26740 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:05.183] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=27260 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:14.350] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=27762 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:23.611] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=28302 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:32.271] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=28841 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:41.376] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=29376 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:50.142] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=29897 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:27:58.557] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=30405 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:08.090] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=30966 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:17.607] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=31493 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:26.853] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=31987 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:36.553] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=32528 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:28:45.867] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=33136 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`


