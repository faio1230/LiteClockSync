# Heartbeat層 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 機器が動いているかをLANで知らせ合う `LiteClockSync.Heartbeat` パッケージと、送り手・受け手のコンソールのデモを追加する。60fpsの現場で、相手の停止を3フレーム（50ms）以内に検知できること。

**Architecture:** 送り手は専用スレッドから40バイトのUDPパケットを一定間隔（既定8ms）で複数の宛先へ送る。受け手は受信スレッドと判定スレッドを持ち、相手ごとに `Alive` / `Stalled` / `Lost` を判定してイベントで知らせる。判定の中身は時刻を引数で受け取る純粋なクラスに分け、時間に依存しないテストで確かめる。ClockにもTimelineにも依存しない。

**Tech Stack:** C# 8 / .NET Standard 2.1（ライブラリ）、.NET 8（デモとテスト）、`System.Net.Sockets.Socket`、Unity UPMパッケージ。外部依存なし。

**Spec:** `docs/superpowers/specs/2026-12-06-redundancy-design.md` の「1. Heartbeat層」。同じ設計書の「2」「3」（ClockとTimelineのホストの冗長化）はこの計画の対象外で、別の計画で扱う。

## Global Constraints

- 作業は `main` から切ったブランチ `feature/heartbeat` で行う。タスクごとにコミットする。プッシュとマージは利用者の指示を待つ。
- `git add -A` と `git add .` を使わない。変更したファイルを名前で指定する（リポジトリ直下の `reports/` と `research_notes/` は意図して未追跡）。
- コミットメッセージの末尾に `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>` を付ける。
- ライブラリは `netstandard2.1`、`LangVersion 8.0`、`Nullable enable`、`TreatWarningsAsErrors true`。Unity 2022.3以降で使えること。Unity APIを参照しない。各 `.cs` の1行目は `#nullable enable`。
- 外部パッケージを追加しない。通知はC#標準の `event`。
- コア（`packages/com.liteclocksync.core`）とTimeline層（`packages/com.liteclocksync.timeline`）のコードと通信形式は変更しない。Heartbeat層はどちらも参照しない。
- ソースの実体は `packages/com.liteclocksync.heartbeat/Runtime/*.cs`。`src/LiteClockSync.Heartbeat` はそれをリンクするだけ（`src/LiteClockSync.Timeline` と同じ形）。
- UPMパッケージ内のすべてのファイルとフォルダに `.meta` を付ける（書式はTimeline層の同種のファイルに合わせ、GUIDは新しい32桁の16進数。`packages/` 全体で重複させない）。
- テストは既存と同じ実行プログラム形式（`tests/LiteClockSync.Tests`）。実行は `dotnet build LiteClockSync.sln -c Release` の後に `dotnet run --project tests/LiteClockSync.Tests -c Release --no-build`。既存の24項目を壊さない。
- 既定ポート45882。パケット先頭は `LCSH`、バージョン1、ビッグエンディアン、40バイト固定。
- 状態名は `Alive`、`Stalled`、`Lost`。文書でも英語のまま書く。
- 層の名前は英語で書く（Clock / Timeline / Heartbeat）。説明文は日本語。
- 既定値: 送信間隔8ms（1ms〜1秒）、`LostAfter` 100ms、`StallAfter` 100ms、channel 0。
- ライブラリは切り替えも復帰も自動では行わない。スイッチャー（ATEM、vMix、OSC）への送信はこのリポジトリに入れない。
- 文書は日本語が既定。`README.md` と `README.ja.md` はバイト単位で同じ内容（LF）に保つ。`README.en.md` は同じ内容の英語。検証していない精度や検知時間を保証する書き方をしない。負荷の数字は「計算上」か「この環境での実測」かを書き分ける。
- このPCのWindowsファイアウォールは、サンプルのexeを直接動かすと受信を止めることがある。デモの動作確認は `dotnet <dll>` で行う。

## Review Focus

設計が明記していないが、使う人が踏みやすい状況。各行のテストは、担当タスクの手順に入れてある。

1. **宛先がまだ起動していない／途中で落ちた**（WindowsではICMPの到達不能が返り、次の `SendTo` が `ConnectionReset` で失敗する）: 送り手は止まらず、ほかの宛先へ送り続ける。→ Task 2
2. **`PeerChanged` の購読側が例外を投げた／長く止まった**: 判定スレッドは止まらず、ほかの相手の判定も続く。→ Task 3
3. **1台のPCで送り手を2つ動かした**（主と予備を同じPCで試す）: channelが違えば別の相手として扱い、再起動と誤認しない。→ Task 3
4. **相手の送信間隔が受け手のしきい値より長い**（送信1秒間隔、`LostAfter` 100ms）: しきい値が送信間隔の3倍まで延び、`Lost` と `Alive` を行き来しない。→ Task 3
5. **アプリが `Tick()` を一度も呼ばない**（counterを使わない）: `StallAfter` を無効にしていれば `Stalled` にならない。有効なら `Stalled` になる（既定の動き）ことを文書に書く。→ Task 3、Task 5

## File Structure

| ファイル | 役割 |
|---|---|
| `packages/com.liteclocksync.heartbeat/package.json`、`README.md`、`LICENSE.md`、各 `.meta` | UPMパッケージ |
| `packages/com.liteclocksync.heartbeat/Runtime/LiteClockSync.Heartbeat.asmdef` | 参照なし、`noEngineReferences: true` |
| `packages/com.liteclocksync.heartbeat/Runtime/HeartbeatPacket.cs` | パケットの組み立てと検証、`PreciseWait`、`InternalsVisibleTo` |
| `packages/com.liteclocksync.heartbeat/Runtime/HeartbeatSender.cs` | 送り手とそのオプション |
| `packages/com.liteclocksync.heartbeat/Runtime/PeerTracker.cs` | 相手ごとの状態の判定（時刻を引数で受け取る） |
| `packages/com.liteclocksync.heartbeat/Runtime/HeartbeatMonitor.cs` | 受け手、オプション、`PeerStatus`、イベントの引数 |
| `src/LiteClockSync.Heartbeat/LiteClockSync.Heartbeat.csproj`、`PACKAGE-README.md` | .NET Standard 2.1のプロジェクト（ソースをリンク） |
| `tests/LiteClockSync.Tests/HeartbeatTests.cs` | テスト（`TimelineTests.cs` と同じ形で `Program.cs` から呼ぶ） |
| `samples/LiteClockSync.Heartbeat/` | コンソールのデモ |
| `docs/heartbeat-protocol.md` | 通信仕様 |

---

### Task 1: パッケージの骨組みとパケット

**Files:**
- Create: `packages/com.liteclocksync.heartbeat/`（`package.json`、`README.md` は1段落の仮の説明、`LICENSE.md` はTimeline層と同じ、`Runtime/LiteClockSync.Heartbeat.asmdef`、`Runtime/HeartbeatPacket.cs`、各 `.meta`）
- Create: `src/LiteClockSync.Heartbeat/LiteClockSync.Heartbeat.csproj`、`src/LiteClockSync.Heartbeat/PACKAGE-README.md`
- Create: `tests/LiteClockSync.Tests/HeartbeatTests.cs`
- Modify: `LiteClockSync.sln`、`tests/LiteClockSync.Tests/LiteClockSync.Tests.csproj`、`tests/LiteClockSync.Tests/Program.cs`（`TimelineTests` の呼び出しの次で `HeartbeatTests` を呼び、合計の表示に含める）

**Interfaces:**
- Produces:
  ```csharp
  namespace LiteClockSync.Heartbeat
  {
      internal readonly struct HeartbeatPacket
      {
          public const int Size = 40;
          public readonly ushort Channel; public readonly ulong Instance, Sequence, Counter;
          public readonly uint Status; public readonly ushort IntervalMilliseconds;
          public HeartbeatPacket(ushort channel, ulong instance, ulong sequence, ulong counter, uint status, ushort intervalMilliseconds);
          public void Write(byte[] buffer);                       // 確保しない。buffer.Length >= 40
          public static bool TryRead(byte[] buffer, int length, out HeartbeatPacket packet);
          public static ulong NewId();                            // 非ゼロの乱数
      }
  }
  ```
- `package.json`: name `com.liteclocksync.heartbeat`、version `0.3.0`、displayName `Lite Clock Sync Heartbeat`、`unity` `2022.3`、`dependencies` は空。csprojもVersion `0.3.0`、`ProjectReference` なし、`PackageTags` は `heartbeat;failover;udp;unity;lan`。

パケット（設計書の表と同じ）:

| 位置 | 長さ | フィールド |
|---|---|---|
| 0 | 4 | `LCSH` |
| 4 | 1 | version = 1 |
| 5 | 1 | type = 1 |
| 6 | 2 | channel（uint16） |
| 8 | 8 | instance（非ゼロ） |
| 16 | 8 | sequence（1以上） |
| 24 | 8 | counter |
| 32 | 4 | status |
| 36 | 2 | interval（ミリ秒、1以上） |
| 38 | 2 | reserved = 0 |

- [ ] **Step 1: 失敗するテストを書く**（`HeartbeatTests.cs`、テスト名 `heartbeat wire golden vector and validation`）

```csharp
var p = new HeartbeatPacket(0x0102, 0x1112131415161718, 9, 10, 0x0A0B0C0D, 8);
var b = new byte[40]; p.Write(b);
Check(Convert.ToHexString(b) == "4C4353480101010211121314151617180000000000000009000000000000000A0A0B0C0D00080000", "wire vector");
Check(HeartbeatPacket.TryRead(b, 40, out var d) && d.Channel == 0x0102 && d.Instance == 0x1112131415161718 && d.Sequence == 9 && d.Counter == 10 && d.Status == 0x0A0B0C0D && d.IntervalMilliseconds == 8, "decode");
foreach (var length in new[] { 0, 39, 41 }) Check(!HeartbeatPacket.TryRead(new byte[64], length, out _), "length");
foreach (var index in new[] { 0, 3, 4, 5, 38, 39 }) { var bad = (byte[])b.Clone(); bad[index] = 99; Check(!HeartbeatPacket.TryRead(bad, 40, out _), "header " + index); }
void Zero(int offset, int count, string what) { var bad = (byte[])b.Clone(); Array.Clear(bad, offset, count); Check(!HeartbeatPacket.TryRead(bad, 40, out _), what); }
Zero(8, 8, "instance 0"); Zero(16, 8, "sequence 0"); Zero(36, 2, "interval 0");
Check(HeartbeatPacket.NewId() != 0, "id");
```

- [ ] **Step 2: テストを実行して失敗を確かめる**（ビルドエラー: `HeartbeatPacket` がない）
- [ ] **Step 3: 骨組みと `HeartbeatPacket` を実装する**。`InternalsVisibleTo("LiteClockSync.Tests")` を `HeartbeatPacket.cs` に置く。
- [ ] **Step 4: ビルドとテスト**。`dotnet build LiteClockSync.sln -c Release`（警告0）、テスト実行で `All 25 tests passed.`
- [ ] **Step 5: コミット** `feat(heartbeat): add package skeleton and LCSH packet`

---

### Task 2: `HeartbeatSender` と高精度の待ち

**Files:**
- Create: `packages/com.liteclocksync.heartbeat/Runtime/HeartbeatSender.cs`（+ `.meta`）
- Modify: `packages/com.liteclocksync.heartbeat/Runtime/HeartbeatPacket.cs`（`PreciseWait` を足す）
- Test: `tests/LiteClockSync.Tests/HeartbeatTests.cs`

**Interfaces:**
- Consumes: `HeartbeatPacket`
- Produces:
  ```csharp
  public sealed class HeartbeatSenderOptions
  {
      public TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(8);   // 1ms〜1秒。範囲外は ArgumentOutOfRangeException
      public ushort Channel { get; set; }
  }
  public sealed class HeartbeatSender : IDisposable
  {
      public const int DefaultPort = 45882;
      public static HeartbeatSender Start(IEnumerable<IPEndPoint> targets, HeartbeatSenderOptions? options = null);
      public void Tick();                 // counter を1増やす。送信も待ちもしない（Interlocked）
      public void SetStatus(uint status); // 次のパケットから載る
      public ulong Instance { get; }
      public ulong Counter { get; }
      public long PacketsSent { get; }    // 全宛先の合計
      public Task Completion { get; }
      public void Dispose();              // 何度呼んでもよい
  }
  internal static class PreciseWait
  {
      // Stopwatch の時刻 deadlineTicks まで待つ。stop がセットされたら早く戻る。
      public static void Until(long deadlineTicks, ManualResetEventSlim stop);
  }
  ```
- `targets` は1つ以上。空、null、アドレスファミリーの混在は `ArgumentException`。
- 送信スレッド: `LongRunning` のタスクか専用 `Thread`（`IsBackground = true`、優先度 `AboveNormal`）。周期は「前回の予定時刻 + Interval」で決め、遅れても詰めて連射しない（予定時刻を過ぎていたら、いまを起点に取り直す）。
- 1回の周期で、同じsequenceのパケットを全宛先へ送る。バッファは1つを使い回し、パケットごとに確保しない。1つの宛先への `SocketException` は捨てて次の宛先へ進む。
- パケットの interval は `Interval` をミリ秒に切り上げた値（最小1）。

`PreciseWait.Until` の決め方:
- 残りが2msを超える間は、OSの待ちを使う。Windowsでは `Thread.Sleep(1)` が約15.6ms刻みになる環境があるので、`CreateWaitableTimerExW`（`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` = 0x2）と `SetWaitableTimer`、`WaitForSingleObject` をP/Invokeで使う。作成に失敗した場合と、Windows以外では `Thread.Sleep(1)` を使う。
- 残り2ms以下は `Thread.SpinWait` / `Thread.Yield` で締める。
- P/Invokeは `RuntimeInformation.IsOSPlatform(OSPlatform.Windows)` のときだけ呼ぶ。

- [ ] **Step 1: 失敗するテストを書く**
  - `heartbeat sender options and arguments`: `Interval` が0.5msと2秒で `ArgumentOutOfRangeException`。空の宛先で `ArgumentException`。
  - `heartbeat sender sends to every target and survives a dead one`: ループバックにUDPソケットを2つ開き（受信A、受信B）、誰も待ち受けていないポート1つと合わせて3つを宛先にする。`Interval` 8ms、channel 7。1秒以内にAとBの両方が正しい形式のパケットを受け、channelが7、instanceが `sender.Instance`、同じsequenceがAとBに届くこと。`Tick()` を3回呼んだあとのパケットでcounterが3、`SetStatus(5)` のあとstatusが5。`Dispose()` を2回呼んでも例外が出ず、`Completion` が正常に終わること。
  - `heartbeat sender keeps its interval`: `Interval` 8msで2秒送り、受信側で受けた時刻の間隔の平均が4ms以上16ms以下であること（CIの揺れを見込んだ広い幅。性能の仕様ではない）。
- [ ] **Step 2: 失敗を確かめる**
- [ ] **Step 3: 実装する**
- [ ] **Step 4: ビルドとテスト**。`All 28 tests passed.`
- [ ] **Step 5: 間隔を測って報告に書く**。テストとは別に、Releaseビルドで8ms・4ms・2msの各間隔を10秒ずつ送り、受信側の間隔の平均・p50・p99・最大と、その間のプロセスのCPU時間（`Process.TotalProcessorTime` の差）を測る（一時的なコードでよい。コミットしない。Task 4のデモの `measure` で同じことをする）。8msで平均が8±0.5ms、p99が12ms以下、CPUが1コアの5%以下に収まらない場合は、収まらない数字をそのまま報告に書き、DONE_WITH_CONCERNS で返す。黙ってスピンの割合を増やさない。
- [ ] **Step 6: コミット** `feat(heartbeat): add HeartbeatSender with precise interval`

---

### Task 3: `PeerTracker` と `HeartbeatMonitor`

**Files:**
- Create: `packages/com.liteclocksync.heartbeat/Runtime/PeerTracker.cs`、`HeartbeatMonitor.cs`（+ `.meta`）
- Test: `tests/LiteClockSync.Tests/HeartbeatTests.cs`

**Interfaces:**
- Consumes: `HeartbeatPacket`、`PreciseWait`、`HeartbeatSender`（ループバックのテストで使う）
- Produces:
  ```csharp
  public enum PeerState { Alive, Stalled, Lost }

  public sealed class HeartbeatMonitorOptions
  {
      public TimeSpan LostAfter { get; set; } = TimeSpan.FromMilliseconds(100);   // 3ms〜1分
      public TimeSpan? StallAfter { get; set; } = TimeSpan.FromMilliseconds(100); // null で無効。設定するなら 3ms〜1分
      public static HeartbeatMonitorOptions ForFrameRate(double framesPerSecond, int frames = 3);
          // LostAfter = StallAfter = frames / framesPerSecond。fps は 1〜1000、frames は 1〜1000
  }

  public sealed class PeerStatus            // 不変のスナップショット
  {
      public IPAddress Address { get; }
      public ushort Channel { get; }
      public PeerState State { get; }
      public bool Seen { get; }                    // パケットを1つでも受けたか（登録だけの相手は false）
      public ulong Instance { get; }               // 未受信は 0
      public ulong Sequence { get; }
      public ulong Counter { get; }
      public uint Status { get; }
      public int IntervalMilliseconds { get; }
      public long LostPackets { get; }             // 同じ instance の中で sequence が飛んだ数の合計
      public double SecondsSinceLastPacket { get; } // 未受信は PositiveInfinity
  }

  public sealed class PeerChangedEventArgs : EventArgs
  {
      public PeerStatus Peer { get; }
      public PeerState Previous { get; }
      public PeerState Current { get; }
      public bool Restarted { get; }               // instance が変わった
  }

  public sealed class HeartbeatMonitor : IDisposable
  {
      public static HeartbeatMonitor Start(IPEndPoint listen, HeartbeatMonitorOptions? options = null);
      public IPEndPoint LocalEndpoint { get; }
      public void Expect(IPAddress source, ushort channel = 0);
      public IReadOnlyList<PeerStatus> Peers { get; }
      public event EventHandler<PeerChangedEventArgs>? PeerChanged;
      public Task Completion { get; }
      public void Dispose();
  }

  internal sealed class PeerTracker
  {
      public PeerTracker(double lostAfterSeconds, double? stallAfterSeconds);
      public void Expect(IPAddress source, ushort channel);
      public void Receive(IPAddress source, in HeartbeatPacket packet, double now);
      public void Evaluate(double now, List<PeerChangedEventArgs> changes);   // 変化を changes に足す
      public PeerStatus[] Snapshot(double now);
  }
  ```

判定の規則（`PeerTracker`）:
- 相手のキーは（送信元IPアドレス、channel）。相手は最大256件。上限を超えた新しい相手は無視する。
- 登録（`Expect`）した相手は、未受信の間 `Lost`、`Seen == false`。登録時にイベントは出さない。
- 未登録の相手は、最初のパケットで一覧に加わる。前の状態を `Lost` として `Lost → Alive` のイベントを出す。
- 同じinstanceで、sequenceが前に受けた値以下のパケットは捨てる。sequenceが2以上飛んだら、飛んだ数を `LostPackets` に足す。
- instanceが変わったら、sequence・counterの起点を取り直し、次の `Evaluate` で `Restarted == true` のイベントを1つ出す（状態が変わらなくても出す）。`LostPackets` は0に戻す。
- 有効な `LostAfter` = max(設定値, 相手の interval × 3)。最後のパケットから有効な `LostAfter` を超えたら `Lost`。
- `StallAfter` が有効で、`Lost` でなく、counterが最後に変わった時刻（最初のパケットを受けた時刻を起点とする）から `StallAfter` を超えたら `Stalled`。counterが変われば `Alive`。
- `Lost` は `Stalled` より優先する。
- イベントは、`Evaluate` が見つけた状態の変化1つにつき1つ。

`HeartbeatMonitor`:
- スレッドは2つ。受信スレッドは `Socket.ReceiveFrom` で待ち、正しい形式のパケットを `PeerTracker.Receive` に渡す。判定スレッドは `PreciseWait` で2msごとに `Evaluate` を呼び、変化をロックの外で `PeerChanged` に渡す。
- `PeerChanged` のハンドラーが投げた例外は捨てる。判定は続ける。
- 受信バッファは使い回す。.NET Standard 2.1の `ReceiveFrom` が呼び出しごとに確保する分は許容する。
- 時刻は `Stopwatch`。
- `Dispose` は何度呼んでもよい。破棄後の `Peers` は最後のスナップショットを返すか空を返す（どちらかに決めてXMLコメントに書く）。

- [ ] **Step 1: 失敗するテストを書く（`PeerTracker`、時刻は引数で与える）**
  - `heartbeat tracker lost and recovery`: `lostAfter` 0.1、`stallAfter` null。t=0から8msごとにsequenceを1ずつ増やして10個渡す。`Evaluate(0.08)` で `Lost → Alive` が1つ。`Evaluate(0.17)` では変化なし（最後のパケットは0.072）。`Evaluate(0.18)` で `Alive → Lost`。t=0.5に次のパケットを渡すと `Lost → Alive`。
  - `heartbeat tracker stalled and recovery`: `stallAfter` 0.05。counterを毎回1増やして0.1秒分渡し、そのあとcounterを止めたまま0.1秒分渡す。counterが止まってから0.05秒を超えた `Evaluate` で `Alive → Stalled`、counterが進むと `Stalled → Alive`。パケットも止めると `Stalled → Lost`。
  - `heartbeat tracker tolerates loss and counts it`: 8ms間隔で、5個続けて抜いても（40ms）状態が変わらず、`LostPackets` が5。
  - `heartbeat tracker restart, expected peers, reordering and channels`: `Expect` した相手が `Snapshot` で `Lost`・`Seen == false`、最初のパケットで `Lost → Alive`。instanceを変えると `Restarted == true` が1つ出て `LostPackets` が0。sequenceが戻ったパケットは無視（`Sequence` が変わらない）。同じアドレスでchannelが違う2つは別の相手で、互いに `Restarted` を出さない。
  - `heartbeat tracker extends thresholds for slow senders`: interval 1000のパケットを1秒ごとに渡し、`lostAfter` 0.1でも2.9秒後まで `Alive`、3.1秒後に `Lost`。
  - `heartbeat monitor options`: `LostAfter` 1msと2分、`StallAfter` 1msで `ArgumentOutOfRangeException`。`ForFrameRate(60)` が両方50ms（±0.01ms）、`ForFrameRate(30)` が100ms、`ForFrameRate(0)` と `frames: 0` が例外。
- [ ] **Step 2: 失敗を確かめる**
- [ ] **Step 3: `PeerTracker` を実装してテストを通す**
- [ ] **Step 4: 失敗するテストを書く（ループバック）**
  - `heartbeat monitor follows a sender over loopback`: 受け手を `127.0.0.1:0` で開き、`LostAfter` 150ms・`StallAfter` 150ms。1つ目の `PeerChanged` ハンドラーは必ず例外を投げ、2つ目は引数を記録する。送り手（8ms、channel 3）を始め、別スレッドで5msごとに `Tick()` を呼ぶ。1秒以内に `Lost → Alive`（`Restarted == false`）。`Tick()` を止めると1秒以内に `Alive → Stalled`、再開すると `Stalled → Alive`。送り手を `Dispose` すると `Lost` が出て、その時刻が `Dispose` から150ms以上、400ms以内（広い幅。性能の仕様ではない）。新しい送り手を同じchannelで始めると `Lost → Alive` で `Restarted == true`。`Peers` に相手が1つで、`Counter` が進んでいること。受け手の `Dispose` を2回呼んでも例外が出ず、`Completion` が正常に終わること。
- [ ] **Step 5: `HeartbeatMonitor` を実装してテストを通す**
- [ ] **Step 6: ビルドとテスト**。`All 35 tests passed.`
- [ ] **Step 7: コミット** `feat(heartbeat): add HeartbeatMonitor with Alive/Stalled/Lost`

---

### Task 4: コンソールのデモ

**Files:**
- Create: `samples/LiteClockSync.Heartbeat/LiteClockSync.Heartbeat.Sample.csproj`（.NET 8、`AssemblyName` は `LiteClockSync.Heartbeat.Sample`。ライブラリのアセンブリ名と重ならないようにする）、`Program.cs`
- Modify: `LiteClockSync.sln`

使い方（引数は順番どおり）:

```text
send <宛先[,宛先...]> [intervalMs=8] [fps=60] [channel=0]
watch [待ち受けるIP=0.0.0.0] [lostMs=100] [stallMs=100] [登録する相手のIP,...]
measure <宛先> [intervalMs=8] [seconds=10]
```

- 宛先は `IP` か `IP:ポート`（ポートの既定は45882）。
- `send`: 送り手を始め、`fps` の間隔で `Tick()` を呼ぶ。1秒ごとに1行（送ったパケット数、counter）。端末では S で `Tick()` の停止と再開を切り替え（`Stalled` を試す）、Q で終了。入力がリダイレクトされているときはキーを読まない。
- `watch`: 相手ごとの状態を1秒ごとに1行ずつ表示し、`PeerChanged` が出たらすぐに1行出す（時刻は開始からの秒、ミリ秒まで）。`stallMs` に0を渡すと無効。
- `measure`: 自分のループバック、または指定の宛先へ送りながら、同じプロセスで受けて、受信間隔の平均・p50・p99・最大と、プロセスのCPU時間の割合を表示する。宛先がループバックでないときは送信側の数字（送信時刻の間隔）だけを表示する。
- 既存のサンプルと同じく、5秒たっても相手が1つも見えないときは、ファイアウォールの確認を促すヒントを標準エラーに1回出す（`watch`）。

- [ ] **Step 1: 実装する**
- [ ] **Step 2: 動作を確かめる**（`dotnet <dll>` で実行）
  - 端末を2つ使い、`watch 127.0.0.1` と `send 127.0.0.1` で `Lost → Alive` が出ること。`send` を止めると `Alive → Lost` が出ること。
  - `send` の出力をファイルにリダイレクトして3秒動かし、キー入力なしで動き続けること。
  - `measure 127.0.0.1 8 10`、`4`、`2` の3通りを実行し、出力を報告に貼る。
- [ ] **Step 3: コミット** `feat(samples): add heartbeat console demo`

---

### Task 5: 文書、CI

**Files:**
- Create: `docs/heartbeat-protocol.md`
- Modify: `README.md`、`README.ja.md`（2つは同じ内容）、`README.en.md`、`CHANGELOG.md`、`docs/validation.md`、`packages/com.liteclocksync.heartbeat/README.md`、`src/LiteClockSync.Heartbeat/PACKAGE-README.md`（2つは同じ内容）、`.github/workflows/ci.yml`

書くこと:
- `docs/heartbeat-protocol.md`: パケットの表と例（Task 1の既知のバイト列）、受け付ける値、送り手の動き、受け手の判定の規則、既定値、推奨値の表、負荷の見積もり、限界。推奨値と負荷の表は設計書の「1. Heartbeat層」から写す。負荷は「計算上の値」と明記し、Task 4の `measure` の実測（この開発PCでの値）を別の表で足す。
- 限界として必ず書くこと: 2台だけで互いを監視すると「相手が止まった」と「自分の回線が切れた」を区別できない（第3のマシンでも受け手を動かす構成を勧める）。分かるのはパケットが届いているかとcounterが進んでいるかだけで、正しい映像が出ているかは分からない。しきい値を短くすると、OSの一時的な停止やガベージコレクションで誤検知しやすくなる。Wi-Fiでは誤検知が増えるので有線を勧める。`Tick()` を呼ばないアプリは `StallAfter` を無効にする。認証はない。
- README: 冒頭の近くに、Lite Clock Syncが Clock / Timeline / Heartbeat の3層からなることを表で示す。Heartbeatの節（何をするか、C#の最小の使用例、60fpsでの設定例 `HeartbeatMonitorOptions.ForFrameRate(60)`、デモの使い方、限界、スイッチャーへの送信は別のアダプタで行うこと、切り替え後に自動で戻さない運用の勧め）。用途の例として、Unity、C#のアプリ、Unreal Engineなどでの同期再生を挙げる。
- 層の名前としての表記を Clock / Timeline / Heartbeat にそろえる。ただし仕組みの説明で使っている「共通時計」「再生位置」などの言葉は残す（名前だけを英語にし、説明は日本語）。タイムコードは「Timelineの位置の表示形式の1つ」と説明する。
- `CHANGELOG.md`: 先頭に「0.3.0 — 未リリース」を作り、Heartbeat層の追加を書く。
- `docs/validation.md`: テストの項目数（35）とHeartbeatの11項目の一覧、ループバックの結果は同一PCのものであること、別PC間・実機での検知時間は測っていないことを書く。
- `ci.yml`: `dotnet pack src/LiteClockSync.Heartbeat -c Release --no-build -o artifacts/packages` を足す。

- [ ] **Step 1: 文書を書く**
- [ ] **Step 2: 確かめる**。`cmp README.md README.ja.md` が一致。`dotnet build LiteClockSync.sln -c Release` が警告0、テストが `All 35 tests passed.`、`dotnet pack src/LiteClockSync.Heartbeat -c Release --no-build -o artifacts/packages` が成功（`artifacts/` はコミットしない）。READMEの使用例のコードが、実際の公開APIの名前と一致すること。
- [ ] **Step 3: コミット** `docs: document the Heartbeat layer`

公開する日本語の文書は、全タスクの完了後に、管理側（この計画を実行するセッション）がyomiyasuで推敲する。実装者は推敲のスキルを使わなくてよい。
