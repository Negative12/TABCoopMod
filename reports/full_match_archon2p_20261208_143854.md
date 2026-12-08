# Full Natural Match Telemetry Report (archon2p - coop_sniper_archon2p)

- **Timestamp**: 2026-12-08 15:03:43
- **Stop Reason**: Natural levelEnded=true (endStatus=2)
- **Match Progression**: Tick 29 -> 113335 (Day 59 / 80 15h)
- **Wall Duration / Avg TPS**: 1372.7s (82.5 TPS)
- **Outcome**: levelEnded=True, endStatus=2, aliveCC=0
- **Commands Injected**: unit=912, realBuild=776, forceBuild=129, undo=145, destroy=18, repair=179, train=516, cancelQ=64, garrison=39/36, tech=112, mayors=3, speed=82, pauses=25, mfTransfer=0, mfWonder=0

## Peer: full_archon2p_host
- Summary: Errors=63, MATCH=41, Resyncs=1, HardDesync=0, Mismatch=0, Transient=58, Proj=0, SoftAggro=0, SoftPos=1, IdDrift=0, ClientKills=18, AsyncAlign=0

### Reload & Resync Events (9)
| WallTime | GameDay | Tick | Log |
|---|---|---|---|
| 14:39:24.247 | ? | -1 | [14:39:24.247] [INFO] [v0.3.1] [T1] [CoopSessionManager] Exporting Host snapshot to C:\Users\wsh\Documents\My Games\They Are Billions\Saves\coop_host_snapshot.zxsav... |
| 14:39:24.822 | ? | -1 | [14:39:24.822] [INFO] [v0.3.1] [T1] [CoopSessionManager] Host starting symmetric reload of C:\Users\wsh\Documents\My Games\They Are Billions\Saves\coop_host_snapshot.zxsav (585,214 bytes) before broadcasting... |
| 14:39:31.251 | ? | -1 | [14:39:31.251] [INFO] [v0.3.1] [T1] [CoopSessionManager] Host symmetric snapshot reload finished at tick=0 (clientAck=False). |
| 14:39:31.252 | ? | -1 | [14:39:31.252] [INFO] [v0.3.1] [T1] [CoopSessionManager] Broadcasting Snapshot (585,214 bytes in 18 chunks, seed=1958118793, idCounter=4611440910351525388)... |
| 14:54:11.428 | D29 19h | 53640 | [14:54:11.428] [WARN] [v0.3.1] [T1] [CoopSessionManager] L2 Auto-resync triggered after PosDrift(2) at Tick 53640 (MaxDelta=3.8072, NearD2=15, NearD5=296). |
| 14:54:11.491 | ? | -1 | [14:54:11.491] [INFO] [v0.3.1] [T1] [CoopSessionManager] Exporting Host snapshot to C:\Users\wsh\Documents\My Games\They Are Billions\Saves\coop_host_snapshot.zxsav... |
| 14:54:11.879 | ? | -1 | [14:54:11.879] [INFO] [v0.3.1] [T1] [CoopSessionManager] Host starting symmetric reload of C:\Users\wsh\Documents\My Games\They Are Billions\Saves\coop_host_snapshot.zxsav (801,803 bytes) before broadcasting... |
| 14:54:18.471 | ? | -1 | [14:54:18.471] [INFO] [v0.3.1] [T1] [CoopSessionManager] Host symmetric snapshot reload finished at tick=59675 (clientAck=False). |
| 14:54:18.471 | ? | -1 | [14:54:18.471] [INFO] [v0.3.1] [T1] [CoopSessionManager] Broadcasting Snapshot (801,803 bytes in 25 chunks, seed=1958118793, idCounter=4611440910351525388)... |

### Drift Events (77)
| WallTime | GameDay | Tick | Category | Log |
|---|---|---|---|---|
| 14:50:18.293 | D20 04h | 36360 | SOFT_POS | [14:50:18.293] [WARN] [v0.3.1] [T1] [StateChecksum] SOFT POS DRIFT Client(2) at Tick 36360 (Life/Aggro/Entity/Proj/Econ MATCH! CoarseDiff=True, mode=async_align). |
| 14:50:27.771 | D20 13h | 37020 | TRANSIENT | [14:50:27.771] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 37020 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=1 econStreak=0/0 entityStreak=0). |
| 14:50:29.976 | ? | -1 | CLIENT_KILL | [14:50:29.976] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/2 |
| 14:50:31.075 | D20 16h | 37260 | TRANSIENT | [14:50:31.075] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 37260 (Life=True Aggro=True Entity=True(d=2) Econ=False CoarseDiff=True streak=5 econStreak=0/0 entityStreak=0). |
| 14:50:35.762 | D20 20h | 37560 | TRANSIENT | [14:50:35.762] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 37560 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=10 econStreak=0/0 entityStreak=0). |
| 14:50:36.252 | ? | -1 | CLIENT_KILL | [14:50:36.252] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:50:40.193 | D21 00h | 37860 | TRANSIENT | [14:50:40.193] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 37860 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=15 econStreak=0/0 entityStreak=0). |
| 14:50:43.244 | ? | -1 | CLIENT_KILL | [14:50:43.244] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/2 |
| 14:50:44.682 | D21 04h | 38160 | TRANSIENT | [14:50:44.682] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 38160 (Life=True Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=20 econStreak=0/0 entityStreak=0). |
| 14:50:46.952 | ? | -1 | CLIENT_KILL | [14:50:46.952] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:50:49.338 | D21 08h | 38460 | TRANSIENT | [14:50:49.338] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 38460 (Life=True Aggro=True Entity=True(d=1) Econ=False CoarseDiff=True streak=25 econStreak=0/0 entityStreak=0). |
| 14:50:53.706 | ? | -1 | CLIENT_KILL | [14:50:53.706] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/2 |
| 14:50:53.953 | D21 12h | 38760 | TRANSIENT | [14:50:53.953] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 38760 (Life=True Aggro=True Entity=True(d=1) Econ=False CoarseDiff=True streak=30 econStreak=0/0 entityStreak=0). |
| 14:50:58.757 | ? | -1 | CLIENT_KILL | [14:50:58.757] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:50:58.882 | D21 16h | 39060 | TRANSIENT | [14:50:58.882] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 39060 (Life=True Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=35 econStreak=0/0 entityStreak=0). |
| 14:51:03.519 | D21 20h | 39360 | TRANSIENT | [14:51:03.519] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 39360 (Life=True Aggro=True Entity=True(d=1) Econ=False CoarseDiff=True streak=40 econStreak=0/0 entityStreak=0). |
| 14:51:04.691 | ? | -1 | CLIENT_KILL | [14:51:04.691] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:51:08.294 | D22 00h | 39660 | TRANSIENT | [14:51:08.294] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 39660 (Life=True Aggro=True Entity=True(d=4) Econ=False CoarseDiff=True streak=45 econStreak=0/0 entityStreak=0). |
| 14:51:09.911 | ? | -1 | CLIENT_KILL | [14:51:09.911] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:51:13.255 | D22 04h | 39960 | TRANSIENT | [14:51:13.255] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 39960 (Life=True Aggro=True Entity=True(d=1) Econ=False CoarseDiff=True streak=50 econStreak=0/0 entityStreak=0). |
| 14:51:13.801 | ? | -1 | CLIENT_KILL | [14:51:13.801] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:51:17.864 | D22 08h | 40260 | TRANSIENT | [14:51:17.864] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 40260 (Life=True Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=55 econStreak=0/0 entityStreak=0). |
| 14:51:19.510 | ? | -1 | CLIENT_KILL | [14:51:19.510] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:51:22.498 | D22 12h | 40560 | TRANSIENT | [14:51:22.498] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 40560 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=60 econStreak=0/0 entityStreak=0). |
| 14:51:27.001 | D22 16h | 40860 | TRANSIENT | [14:51:27.001] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 40860 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=65 econStreak=0/0 entityStreak=0). |
| 14:51:32.081 | D22 20h | 41160 | TRANSIENT | [14:51:32.081] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 41160 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=70 econStreak=0/0 entityStreak=0). |
| 14:51:36.392 | D23 00h | 41460 | TRANSIENT | [14:51:36.392] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 41460 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=75 econStreak=0/0 entityStreak=0). |
| 14:51:40.533 | D23 04h | 41760 | TRANSIENT | [14:51:40.533] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 41760 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=80 econStreak=0/0 entityStreak=0). |
| 14:51:44.716 | D23 08h | 42060 | TRANSIENT | [14:51:44.716] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 42060 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=85 econStreak=0/0 entityStreak=0). |
| 14:51:48.653 | D23 12h | 42360 | TRANSIENT | [14:51:48.653] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 42360 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=90 econStreak=0/0 entityStreak=0). |
| 14:51:52.588 | D23 16h | 42660 | TRANSIENT | [14:51:52.588] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 42660 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=95 econStreak=0/0 entityStreak=0). |
| 14:51:56.401 | D23 20h | 42960 | TRANSIENT | [14:51:56.401] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 42960 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=100 econStreak=0/0 entityStreak=0). |
| 14:52:00.332 | D24 00h | 43260 | TRANSIENT | [14:52:00.332] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 43260 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=105 econStreak=0/0 entityStreak=0). |
| 14:52:04.014 | D24 04h | 43560 | TRANSIENT | [14:52:04.014] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 43560 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=110 econStreak=0/0 entityStreak=0). |
| 14:52:07.709 | D24 08h | 43860 | TRANSIENT | [14:52:07.709] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 43860 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=115 econStreak=0/0 entityStreak=0). |
| 14:52:10.495 | ? | -1 | CLIENT_KILL | [14:52:10.495] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:52:11.578 | D24 12h | 44160 | TRANSIENT | [14:52:11.578] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 44160 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=120 econStreak=0/0 entityStreak=0). |
| 14:52:15.358 | D24 16h | 44460 | TRANSIENT | [14:52:15.358] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 44460 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=125 econStreak=0/0 entityStreak=0). |
| 14:52:19.143 | D24 20h | 44760 | TRANSIENT | [14:52:19.143] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 44760 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=130 econStreak=0/0 entityStreak=0). |
| 14:52:23.804 | D25 00h | 45060 | TRANSIENT | [14:52:23.804] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 45060 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=135 econStreak=0/0 entityStreak=0). |
| 14:52:27.687 | D25 04h | 45360 | TRANSIENT | [14:52:27.687] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 45360 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=140 econStreak=0/0 entityStreak=0). |
| 14:52:29.845 | ? | -1 | CLIENT_KILL | [14:52:29.845] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:52:31.642 | D25 08h | 45660 | TRANSIENT | [14:52:31.642] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 45660 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=145 econStreak=0/0 entityStreak=0). |
| 14:52:35.283 | D25 12h | 45960 | TRANSIENT | [14:52:35.283] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 45960 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=150 econStreak=0/0 entityStreak=0). |
| 14:52:39.024 | D25 16h | 46260 | TRANSIENT | [14:52:39.024] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 46260 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=155 econStreak=0/0 entityStreak=0). |
| 14:52:42.552 | D25 20h | 46560 | TRANSIENT | [14:52:42.552] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 46560 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=160 econStreak=0/0 entityStreak=0). |
| 14:52:46.335 | D26 00h | 46860 | TRANSIENT | [14:52:46.335] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 46860 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=165 econStreak=0/0 entityStreak=0). |
| 14:52:49.842 | D26 04h | 47160 | TRANSIENT | [14:52:49.842] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 47160 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=170 econStreak=0/0 entityStreak=0). |
| 14:52:53.655 | D26 08h | 47460 | TRANSIENT | [14:52:53.655] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 47460 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=175 econStreak=0/0 entityStreak=0). |
| 14:52:57.511 | D26 12h | 47760 | TRANSIENT | [14:52:57.511] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 47760 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=180 econStreak=0/0 entityStreak=0). |
| 14:53:01.202 | D26 16h | 48060 | TRANSIENT | [14:53:01.202] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 48060 (Life=True Aggro=True Entity=True(d=1) Econ=False CoarseDiff=True streak=185 econStreak=0/0 entityStreak=0). |
| 14:53:01.891 | ? | -1 | CLIENT_KILL | [14:53:01.891] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:53:05.326 | D26 20h | 48360 | TRANSIENT | [14:53:05.326] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 48360 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=190 econStreak=0/0 entityStreak=0). |
| 14:53:09.361 | D27 00h | 48660 | TRANSIENT | [14:53:09.361] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 48660 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=195 econStreak=0/0 entityStreak=0). |
| 14:53:13.329 | D27 04h | 48960 | TRANSIENT | [14:53:13.329] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 48960 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=200 econStreak=0/0 entityStreak=0). |
| 14:53:16.132 | ? | -1 | CLIENT_KILL | [14:53:16.132] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:53:17.657 | D27 08h | 49260 | TRANSIENT | [14:53:17.657] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 49260 (Life=True Aggro=True Entity=True(d=3) Econ=False CoarseDiff=True streak=205 econStreak=0/0 entityStreak=0). |
| 14:53:19.175 | ? | -1 | CLIENT_KILL | [14:53:19.175] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=2/7 |
| 14:53:21.542 | D27 12h | 49560 | TRANSIENT | [14:53:21.542] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 49560 (Life=True Aggro=True Entity=True(d=2) Econ=False CoarseDiff=True streak=210 econStreak=0/0 entityStreak=0). |
| 14:53:25.205 | D27 16h | 49860 | TRANSIENT | [14:53:25.205] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 49860 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=215 econStreak=0/0 entityStreak=0). |
| 14:53:28.638 | D27 20h | 50160 | TRANSIENT | [14:53:28.638] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 50160 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=220 econStreak=0/0 entityStreak=0). |
| 14:53:29.006 | ? | -1 | CLIENT_KILL | [14:53:29.006] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/1 |
| 14:53:32.343 | D28 00h | 50460 | TRANSIENT | [14:53:32.343] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 50460 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=225 econStreak=0/0 entityStreak=0). |
| 14:53:37.437 | D28 04h | 50760 | TRANSIENT | [14:53:37.437] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 50760 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=230 econStreak=0/0 entityStreak=0). |
| 14:53:40.977 | D28 08h | 51060 | TRANSIENT | [14:53:40.977] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 51060 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=235 econStreak=0/0 entityStreak=0). |
| 14:53:44.647 | D28 12h | 51360 | TRANSIENT | [14:53:44.647] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 51360 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=240 econStreak=0/0 entityStreak=0). |
| 14:53:47.942 | D28 16h | 51660 | TRANSIENT | [14:53:47.942] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 51660 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=245 econStreak=0/0 entityStreak=0). |
| 14:53:51.266 | D28 20h | 51960 | TRANSIENT | [14:53:51.266] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 51960 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=250 econStreak=0/0 entityStreak=0). |
| 14:53:54.825 | D29 00h | 52260 | TRANSIENT | [14:53:54.825] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 52260 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=255 econStreak=0/0 entityStreak=0). |
| 14:53:58.092 | D29 04h | 52560 | TRANSIENT | [14:53:58.092] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 52560 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=260 econStreak=0/0 entityStreak=0). |
| 14:54:01.539 | D29 08h | 52860 | TRANSIENT | [14:54:01.539] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 52860 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=265 econStreak=0/0 entityStreak=0). |
| 14:54:04.906 | D29 12h | 53160 | TRANSIENT | [14:54:04.906] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 53160 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=270 econStreak=0/0 entityStreak=0). |
| 14:54:08.263 | D29 16h | 53460 | TRANSIENT | [14:54:08.263] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 53460 (Life=False Aggro=True Entity=False(d=0) Econ=False CoarseDiff=True streak=275 econStreak=0/0 entityStreak=0). |
| 15:03:35.009 | ? | -1 | CLIENT_KILL | [15:03:35.009] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=5/5 |
| 15:03:35.445 | D59 09h | 112860 | TRANSIENT | [15:03:35.445] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 112860 (Life=True Aggro=True Entity=True(d=4) Econ=False CoarseDiff=True streak=1 econStreak=0/0 entityStreak=0). |
| 15:03:38.460 | D59 12h | 113100 | TRANSIENT | [15:03:38.460] [WARN] [v0.3.1] [T1] [StateChecksum] TRANSIENT STATE DRIFT Client(2) at Tick 113100 (Life=True Aggro=True Entity=True(d=3) Econ=False CoarseDiff=True streak=5 econStreak=0/0 entityStreak=0). |
| 15:03:40.103 | ? | -1 | CLIENT_KILL | [15:03:40.103] [INFO] [v0.3.1] [T1] [ClientZombieKill] Executed immediate kill batch (from P2): killed=1/7 |

### Errors (50)
- `[14:41:11.821] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=3717 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:41:32.943] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=4856 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:41:53.394] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=5898 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:42:14.426] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=7016 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:42:36.180] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=8130 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:42:57.456] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=9155 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:43:19.458] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=10327 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:43:40.928] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=11507 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:44:01.710] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=12691 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:44:22.423] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=13874 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:44:43.095] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=15048 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:45:04.591] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=16317 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:45:25.959] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=17510 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:45:46.506] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=18673 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:46:07.552] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=19847 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:46:29.675] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=21268 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:46:50.245] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=22661 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:47:11.102] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=24085 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:47:32.829] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=25522 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:47:53.190] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=26853 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:48:14.597] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=28220 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:48:35.709] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=29667 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:48:56.766] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=30962 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:49:18.065] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=32341 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:49:39.617] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=33670 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:50:02.669] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=35274 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:50:23.453] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=36748 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:50:44.165] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=38142 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:51:06.001] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=39532 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:51:27.161] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=40885 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:51:49.242] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=42420 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:52:10.593] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=44115 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:52:31.155] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=45649 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:52:52.341] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=47382 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:53:13.972] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=49040 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:53:36.274] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=50685 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:53:57.950] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=52573 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:54:40.453] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=61022 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:55:01.808] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=63044 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:55:23.720] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=65067 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:55:45.232] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=67119 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:56:06.702] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=69184 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:56:26.457] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=71087 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:56:47.340] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=72827 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:57:08.005] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=74499 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:57:28.726] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=76581 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:57:49.374] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=78759 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:58:10.312] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=81092 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:58:30.952] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=83353 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:58:52.906] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=85159 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`

## Peer: full_archon2p_client
- Summary: Errors=63, MATCH=0, Resyncs=0, HardDesync=0, Mismatch=0, Transient=0, Proj=0, SoftAggro=0, SoftPos=0, IdDrift=0, ClientKills=0, AsyncAlign=0

### Reload & Resync Events (4)
| WallTime | GameDay | Tick | Log |
|---|---|---|---|
| 14:39:31.266 | ? | -1 | [14:39:31.266] [INFO] [v0.3.1] [T1] [CoopSessionManager] Receiving Snapshot from Host (585,214 bytes, 18 chunks, seed=1958118793, idCounter=4611440910351525388); buffered=0. |
| 14:39:39.709 | ? | -1 | [14:39:39.709] [INFO] [v0.3.1] [T1] [CoopSessionManager] Client finished loading snapshot at tick=0; sent SnapshotLoadedAck and waiting for SessionStart. hud=(0.0,0.0,2880.0x1800.0,anim=False,vis=True,style=AreaInPixels) intro=False(t0=0,vt=0) blurAnim=null rootBlur=0.000 isLoadSave=True unit=2.250 view={X=0,Y=0,Width=2880,Height=1800} screen={X=0,Y=0,Width=2880,Height=1800} cam=(214.3,231.0,83.7x52.3) scale=(34.43,34.43) fixedAR=null |
| 14:54:18.491 | ? | -1 | [14:54:18.491] [INFO] [v0.3.1] [T1] [CoopSessionManager] Receiving Snapshot from Host (801,803 bytes, 25 chunks, seed=1958118793, idCounter=4611440910351525388); buffered=0. |
| 14:54:25.082 | ? | -1 | [14:54:25.082] [INFO] [v0.3.1] [T1] [CoopSessionManager] Client finished loading snapshot at tick=59675; sent SnapshotLoadedAck and waiting for SessionStart. hud=(0.0,0.0,2880.0x1800.0,anim=False,vis=True,style=AreaInPixels) intro=False(t0=0,vt=0) blurAnim=null rootBlur=0.000 isLoadSave=True unit=2.250 view={X=0,Y=0,Width=2880,Height=1800} screen={X=0,Y=0,Width=2880,Height=1800} cam=(214.3,231.0,83.7x52.3) scale=(34.43,34.43) fixedAR=null |

### Drift Events (2)
| WallTime | GameDay | Tick | Category | Log |
|---|---|---|---|---|
| 14:50:23.527 | D20 09h | 36720 | DRIFT_ONSET | [14:50:23.527] [INFO] [v0.3.1] [T1] [DriftOnset] First observed pos drift at Tick=36720: EntityId=7833920026326335557, Type=ZombieWeakC, Pos=(325.372,236.958), MaxDelta=0.2229, Drifted001=31, Rms=0.0755 |
| 15:03:35.677 | D59 09h | 112860 | DRIFT_ONSET | [15:03:35.677] [INFO] [v0.3.1] [T1] [DriftOnset] First observed pos drift at Tick=112860: EntityId=9127956748508856344, Type=ZombieWeakB, Pos=(269.321,240.512), MaxDelta=0.7492, Drifted001=4, Rms=0.4763 |

### Errors (50)
- `[14:41:11.938] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=3717 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:41:33.054] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=4856 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:41:53.528] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=5898 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:42:14.562] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=7016 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:42:36.284] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=8130 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:42:57.581] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=9155 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:43:19.567] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=10327 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:43:41.044] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=11507 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:44:01.845] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=12691 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:44:22.564] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=13874 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:44:43.211] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=15048 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:45:04.695] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=16317 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:45:26.071] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=17510 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:45:46.659] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=18673 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:46:07.669] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=19847 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:46:29.791] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=21268 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:46:50.350] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=22661 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:47:11.230] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=24085 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:47:32.915] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=25522 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:47:53.284] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=26853 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:48:14.704] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=28220 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:48:35.807] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=29667 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:48:56.884] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=30962 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:49:18.175] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=32341 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:49:39.723] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=33670 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:50:02.778] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=35274 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:50:23.582] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=36748 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:50:44.279] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=38142 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:51:06.133] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=39532 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:51:27.325] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=40885 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:51:49.363] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=42420 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:52:10.743] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=44115 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:52:31.339] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=45649 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:52:52.555] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=47382 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:53:14.088] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=49040 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:53:36.406] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=50685 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:53:58.074] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=52573 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:54:40.554] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=61022 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:55:01.910] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=63044 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:55:23.836] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=65067 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:55:45.312] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=67119 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:56:06.792] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=69184 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:56:26.562] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=71087 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:56:47.441] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=72827 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:57:08.104] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=74499 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:57:28.832] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=76581 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:57:49.457] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=78759 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:58:10.388] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=81092 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:58:31.056] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=83353 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`
- `[14:58:53.025] [ERROR] [v0.3.1] [T1] [CommandExecutor] Failed to execute [NetCmd P1 T=85159 CancelQueuedOrder CmdId=0 Entities=1 Pos=(0.0,0.0)]`


