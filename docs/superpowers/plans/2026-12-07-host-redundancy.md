# ホストの冗長化 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** ホストを2台用意すると、片方が止まってもクライアントが自動でもう一方へ移り、Clockの時刻とTimelineの位置が飛ばないようにする。ホスト1台の構成は、今と同じ書き方・同じパケットで動く。

**Architecture:** 予備のホストは主のホストにクライアントとして同期し、同じセッションIDで時刻を配る（`Following`）。主が止まると、それまでの推定を延長して `Reference` に昇格する。役割の決め方（起動・昇格・衝突の解消）、クライアントの候補の選び方、Timelineの写し方は、どれも時刻を引数で受け取る純粋なクラスに分け、時間に依存しないテストで確かめる。ソケットとスレッドを持つクラスは、その純粋なクラスを呼ぶだけにする。

**Tech Stack:** C# 8 / .NET Standard 2.1（ライブラリ）、.NET 8（デモとテスト）、`System.Net.Sockets`、Unity UPMパッケージ。外部依存なし。

**Spec:** `docs/superpowers/specs/2026-12-06-redundancy-design.md` の「2. Clockのホストの冗長化」「3. Timelineのホストの冗長化」「限界」「公開API」「デモ」「テストで確かめること」の7〜22、「文書」。「1. Heartbeat層」は実装済みで、この計画では触らない。

## Global Constraints

- 作業はブランチ `feature/host-redundancy` で行う。`feature/heartbeat` が `main` にマージ済みなら `main` から、まだなら `feature/heartbeat` の先頭から切る。タスクごとにコミットする。プッシュとマージは利用者の指示を待つ。
- `git add -A` と `git add .` を使わない。変更したファイルを名前で指定する（リポジトリ直下の `reports/` と `research_notes/` は意図して未追跡）。
- コミットメッセージの末尾に `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>` を付ける。
- ライブラリは `netstandard2.1`、`LangVersion 8.0`、`Nullable enable`、`TreatWarningsAsErrors true`。Unity 2022.3以降で使えること。Unity APIを参照しない。各 `.cs` の1行目は `#nullable enable`。
- 外部パッケージを追加しない。通知はC#標準の `event`。
- ソースの実体は `packages/com.liteclocksync.core/Runtime/*.cs` と `packages/com.liteclocksync.timeline/Runtime/*.cs`。新しい `.cs` には `.meta` を付ける（書式は同じフォルダの既存の `.meta` に合わせ、GUIDは新しい32桁の16進数。`packages/` 全体で重複させない）。`src/` のプロジェクトがソースをファイル名で列挙していれば、新しいファイルを足す。
- Heartbeat層（`packages/com.liteclocksync.heartbeat`）のコードは変更しない。
- 今ある `LiteClockSyncHost.Start(endpoint)`、`LiteClockSyncClient.Connect(host, options)`、`TimelineHost.Start(clock, endpoint, rate, startFrame)`、`TimelineClient.Connect(clock, host, options)` は残し、動きを変えない。相手を設定しないホストの応答は、今と1バイトも変わらない。
- LCSPはversion 1のまま、48バイト固定。6バイト目を応答のflagsとして使う。bit 0（`0x01`）は `Following`、bit 1（`0x02`）は「副」。要求では0。ほかのビットと7バイト目は0。LCST（Timeline）の通信形式とクライアントの採用規則は変えない。
- 既定値: `ProbeTime` 3秒、`PromoteAfter` 1秒、`FailoverAfter` 1秒、`StandbyPollInterval` 1秒。Timelineの昇格と追い越しで改訂番号に足す値は 1,000,000。衝突の解消で時刻の差を比べるしきい値は1秒。
- 同じセッションIDの中では、ホストが配る時刻を戻さない。段差を作らず、最大1%の速度差で寄せる。
- 止まったホストが復帰しても、クライアントは自動では元のホストへ戻らない。ライブラリは操作（再生・停止など）を転送しない。
- 状態名と役割名（`Reference`、`Following`、`Acquiring`、`Synchronized`、`Holdover`、`Locked`、`Freewheel` など）は英語のまま書く。層の名前も英語（Clock / Timeline / Heartbeat）。説明文は日本語。
- イベントは通信スレッドからロックの外で出す。購読側の例外は握りつぶし、スレッドを止めない。
- テストは既存と同じ実行プログラム形式（`tests/LiteClockSync.Tests`）。実行は `dotnet build LiteClockSync.sln -c Release` の後に `dotnet run --project tests/LiteClockSync.Tests -c Release --no-build`。既存の40項目を壊さない。ループバックのテストは、WindowsのCIでも通る幅にする（CIのWindowsは数十msの遅れが出る）。
- 文書は日本語が既定。`README.md` と `README.ja.md` はバイト単位で同じ内容（LF）に保つ。`README.en.md` は同じ内容の英語。公開する文書に、機器を特定できる情報（ホスト名、IPアドレス、セッションID、MACアドレス）を書かない。検証していない精度や切り替え時間を保証する書き方をしない。「PTPの軽量版」や新しい同期方式とは書かない。
- 公開する日本語の文書の推敲（yomiyasu）は、実装者ではなくコントローラーが最後に行う。
- バージョン: コアとTimeline層を0.3.0にする（`package.json`、`src/*/*.csproj`、Timeline層の `dependencies` のコア）。`CHANGELOG.md` は「0.3.0 — 未リリース」の節に書き足す。

## この計画で決めたこと（設計書が実装者に任せた点と、設計書との差）

設計書の「実装者に任せること」と、読んで決まらなかった点を次のように決めた。利用者の確認を受ける。

1. **`Start` は待たない。** 相手を設定したホストの `Start` はすぐに返り、相手を探す間（最大 `ProbeTime + PromoteAfter × 2`）は `IsReady` が false になる。`WaitForReadyAsync` で待てる。Unityのメインスレッドを止めないためである。
2. **準備ができるまでの読み方。** 準備前は `SessionId` が0、`Role` が `Following`、`Now` は `InvalidOperationException` を投げる。例外を出さない `TryRead(out seconds, out sessionId, out role)` を足す。一度準備ができたあとの `Now` は例外を出さない。
3. **別のセッションIDへ移る間の `Now`。** 応答は止めるが、`Now` は元の系列で進み続け、再取得が終わった時点でセッションIDと一緒に切り替わる。`PromoteAfter` の間に再取得できなければ、元のセッションIDの `Reference` に戻る。
4. **「副」の設定が2台とも同じとき。** `PeerConflict` を出す。セッションIDが違って時刻の差が1秒以上ある場合の規則（あとから始まった系列が譲る）は設定を使わないので、そのまま働く。「副が譲る」規則だけを止める。
5. **`Secondary = true` は `Peer` があるときだけ使える。** `Peer` なしで指定すると `ArgumentException`。0.2.0以前のクライアントが読めない応答を、1台構成で出さないためである。
6. **`HostOptions.PollInterval`（既定250ms）を足す。** 相手へ問い合わせる間隔。設計書の公開APIにはないが、テストを短い時間で回すのに要る。
7. **クライアントの最初のホスト。** 候補の先頭から始める。先頭が `FailoverAfter` の間に応答せず、ほかの候補が応答していれば移る（切り替えと同じ規則）。
8. **新しい検証は候補が2つ以上のときだけ。** `FailoverAfter` と `StandbyPollInterval` の範囲の検証は、候補が1つのときは行わない。今の利用者の設定（長い `PollInterval` など）が例外にならないようにするためである。
9. **ClockとTimelineの組み合わせ。** Clockのホストに相手があるのにTimelineのホストに相手を渡さない場合と、その逆は `ArgumentException`。`TimelineClient` の候補の数は、Clockのクライアントの候補の数と同じでなければならない。
10. **状態がない間のTimelineのホストの読み方。** 写す状態をまだ受けていないホストでは、`Position`・`CurrentFrame`・`Playing`・`FrameRate` が `InvalidOperationException` を投げる。例外を出さない `TryRead(out position)` を足す。
11. **設計書との差: 写す側に回ったときの自分の状態。** 設計書は「そのとき自分が持っていた状態は捨てる」とする。この計画では、相手の改訂番号が自分の配った最大の改訂番号を超えるまで、自分の最後の状態を配り続け（書き込みは不可）、超えた時点で捨てて写し始める。すぐ捨てると、相手の改訂番号が低い間、自分のクライアントが相手の状態を採用できず `Freewheel` に落ちるからである（テストで確かめることの22）。

## Review Focus

設計が明記していないが、使う人が踏みやすい状況。各行のテストは、担当タスクの手順に入れてある。

1. **予備がまだ起動していない／相手のアドレスが間違っている状態で主を起動した**（Windowsでは接続済みUDPソケットの送受信が `ConnectionReset` で失敗する）: 主は `ProbeTime` のあとに `Reference` になり、問い合わせを続け、スレッドは止まらない。→ Task 2
2. **待機中の候補が止まっている**: クライアントは、現在のホストへの問い合わせを遅らせない。採用する測定の数が、候補1つのときと比べて減らない。→ Task 3
3. **今の利用者が `PollInterval` を数秒にしている**（候補1つ）: 新しいオプションの検証で例外にならず、動きも変わらない。→ Task 3
4. **予備のホストの上のアプリが、毎フレーム位置を読み `Report` を呼ぶ**（写す状態がまだない間も）: `TryRead` は false を返し、`Report` は何もしない。描画ループを例外で止めない。→ Task 4
5. **ClockとTimelineで候補の順や数が食い違っている**: `TimelineClient.Connect` が `ArgumentException` を投げる。順の食い違いは検出できないので、文書に「同じ順で渡す」と書く。→ Task 5、Task 7

## File Structure

| ファイル | 役割 |
|---|---|
| `packages/com.liteclocksync.core/Runtime/TimeAndWire.cs`（変更） | `Packet` にflagsを足す |
| `packages/com.liteclocksync.core/Runtime/SynchronizedClock.cs`（変更） | `ClockModel` に、段差なしで始める・測定の窓だけ捨てる操作を足す |
| `packages/com.liteclocksync.core/Runtime/HostRedundancy.cs`（新規） | `HostRole`、`HostOptions`、イベントの引数、役割を決める純粋なクラス `HostRedundancy` |
| `packages/com.liteclocksync.core/Runtime/LiteClockSyncHost.cs`（変更） | 相手への問い合わせのスレッド、役割に応じた応答 |
| `packages/com.liteclocksync.core/Runtime/HostSelector.cs`（新規） | クライアントの候補の状態と、切り替えを決める純粋なクラス `HostSelector`、`HostCandidateStatus`、イベントの引数 |
| `packages/com.liteclocksync.core/Runtime/LiteClockSyncClient.cs`（変更） | 候補ごとのソケット、切り替え |
| `packages/com.liteclocksync.timeline/Runtime/TimelineRedundancy.cs`（新規） | 写す・昇格する・追い越す規則の純粋なクラス `TimelineRedundancy` |
| `packages/com.liteclocksync.timeline/Runtime/TimelineHost.cs`（変更） | 相手への問い合わせのスレッド、書き込みの可否 |
| `packages/com.liteclocksync.timeline/Runtime/TimelineClient.cs`（変更） | 候補ごとのソケット、Clockの現在のホストと対になる候補だけ採用 |
| `tests/LiteClockSync.Tests/RedundancyTests.cs`（新規） | テスト（`HeartbeatTests.cs` と同じ形。`Program.cs` の最後で `passed += await RedundancyTests.RunAsync();`） |
| `samples/LiteClockSync.Timecode/Program.cs`（変更） | 相手と2つ目のホストの指定、役割と現在のホストの表示 |
| `docs/protocol.md`、`docs/timeline-protocol.md`、`docs/validation.md`、README 3つ、`CHANGELOG.md`、各パッケージのREADME | 文書 |

---

### Task 1: LCSPのflagsと、役割を決める規則

**Files:**
- Modify: `packages/com.liteclocksync.core/Runtime/TimeAndWire.cs`、`packages/com.liteclocksync.core/Runtime/SynchronizedClock.cs`
- Create: `packages/com.liteclocksync.core/Runtime/HostRedundancy.cs`（＋ `.meta`）
- Test: `tests/LiteClockSync.Tests/RedundancyTests.cs`（新規）、`tests/LiteClockSync.Tests/Program.cs`（呼び出しを足す）

**Interfaces:**
- Produces:

```csharp
// TimeAndWire.cs
internal readonly struct Packet
{
    public const byte FlagFollowing = 0x01, FlagSecondary = 0x02;
    public readonly byte Flags;                       // 要求では0
    public Packet(byte type, ulong sequence, ulong session, long t1, long t2 = 0, long t3 = 0, byte flags = 0);
}

// SynchronizedClock.cs（ClockModel）
public void Seed(ulong session, double local, double host);  // host から速度1で始める。Ready になる。測定の窓は空
public void DropWindow();                                     // 測定の窓だけ捨てる。読みと速度は続く

// HostRedundancy.cs
public enum HostRole { Reference, Following }
public sealed class HostOptions
{
    public IPEndPoint? Peer { get; set; }
    public bool Secondary { get; set; }
    public TimeSpan ProbeTime { get; set; } = TimeSpan.FromSeconds(3);        // 100ms〜60秒
    public TimeSpan PromoteAfter { get; set; } = TimeSpan.FromSeconds(1);     // PollInterval×2 以上、60秒以下
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250); // 10ms〜1分
    internal void Validate();   // 範囲外は ArgumentOutOfRangeException。Peer なしの Secondary は ArgumentException
}
public sealed class HostRoleChangedEventArgs : EventArgs
{ public HostRole Previous { get; } public HostRole Current { get; } public ulong PreviousSessionId { get; } public ulong SessionId { get; } public bool IsFirst { get; } }

internal enum HostEventKind { RoleChanged, PeerConflict }
internal sealed class HostRedundancy          // スレッドセーフではない。時刻はすべて引数（秒）
{
    public HostRedundancy(bool secondary, double probeTime, double promoteAfter, int minimumSamples, Func<ulong> newSession);
    public bool Ready { get; }        // 役割が一度でも決まったか
    public bool Serving { get; }      // いま要求に応答してよいか
    public HostRole Role { get; }     // Ready の前は Following
    public ulong Session { get; }     // Ready の前は 0
    public byte Flags { get; }        // 応答に載せる値
    public void Start(double local);
    public double Read(double local); // Ready の前は InvalidOperationException。同じ Session の中では戻らない
    public void OnPeerReply(ulong session, byte flags, double t1, double t2, double t3, double t4);
    public void Tick(double local);   // 時間切れの判定
    public bool TryDequeue(out HostEventKind kind, out HostRoleChangedEventArgs? role);
}
```

`HostRedundancy` の規則（設計書「ホストの動き」のとおり。値は引数から）:

- 有効な応答とは、flagsのbit 0が0で、`Following` の間はセッションIDが自分と同じもの。有効な応答だけを時計のモデルに入れる。
- 起動: 応答しない。相手が `Reference` として応答してモデルが `Ready` になれば、相手のセッションIDで `Following`。応答が1つもないまま `probeTime` が過ぎれば、新しいセッションIDで `Reference`（配る時刻は自分の `local` から）。応答があるのに決まらないまま `probeTime + promoteAfter × 2` が過ぎたときも、新しいセッションIDで `Reference`。
- 昇格: `Following` で有効な応答が `promoteAfter` 途絶えたら `Reference`。セッションIDは変えず、モデルの読みをそのまま延長する。
- 衝突: `Reference` のときに相手の `Reference` の応答（bit 0が0）を受けたら、相手の時刻を `t3 + ((t4 - t1) - (t3 - t2)) / 2`、自分の時刻を `Read(t4)` として比べる。
  1. セッションIDが違い、差が1秒以上: 時刻の小さいほうが譲る。
  2. それ以外: 「副」が譲る。相手のflagsのbit 1が自分の設定と同じなら、譲らずに `PeerConflict` を出す（同じ状態が続く間は1回だけ）。
- 同じセッションIDで譲る: すぐ `Following` になり、応答を続け、相手の測定を同じモデルに入れて寄せる。
- 違うセッションIDへ譲る: `Following` になって応答を止め、別のモデルで再取得する。`Ready` になったらセッションIDと読みを切り替えて応答を再開する。有効な応答が `promoteAfter` 途絶えたら、元のセッションIDと元の読みのまま `Reference` に戻る。
- 役割が決まった最初の1回と、役割かセッションIDが変わるたびに `RoleChanged` を積む。

- [ ] **Step 1: 失敗するテストを書く**

`RedundancyTests.cs` を `HeartbeatTests.cs` と同じ骨組み（`Check`、`Near`、`Test`、`AsyncTest`、`Until`、`RunAsync`）で作る。補助として、相手の応答を作る関数を置く。`Reply(r, local, peerOffset, session, flags)` は、往復1ms・相手の時刻が `local + peerOffset` の応答を `r.OnPeerReply` に渡す。

```csharp
Test("LCSP flags: responses carry role bits, requests and unknown bits are rejected", () =>
{
    // flags 0 の応答は既存のバイト列と同じ
    Check(Convert.ToHexString(new Packet(2, 0x0102030405060708, 9, 10, 11, 12).Encode()) ==
        "4C4353500102000001020304050607080000000000000009000000000000000A000000000000000B000000000000000C", "unchanged bytes");
    foreach (byte f in new byte[] { 1, 2, 3 })
    {
        var b = new Packet(2, 1, 9, 10, 11, 12, f).Encode();
        Check(b[6] == f && b[7] == 0, "flags byte");
        Check(Packet.TryDecode(b, out var p) && p.Flags == f, "decode flags");
    }
    var bad = new Packet(2, 1, 9, 10, 11, 12).Encode(); bad[6] = 4; Check(!Packet.TryDecode(bad, out _), "unknown bit");
    bad[6] = 0; bad[7] = 1; Check(!Packet.TryDecode(bad, out _), "byte 7");
    var request = new Packet(1, 1, 0, 10).Encode(); request[6] = 1; Check(!Packet.TryDecode(request, out _), "request flags");
});
```

残りのテスト（名前と確かめる内容。`probeTime = 3`、`promoteAfter = 1`、`minimumSamples = 2`、問い合わせは0.25秒ごととして時刻を進める）:

- `"clock model: seed and window drop keep the reading continuous"`: `Seed(7, 10, 500)` の直後に `Read(10) == 500`、`Read(11) == 501`（誤差1e-9）。そのあと相手の時刻が0.3秒進んでいる測定を入れ続けても、`Read` は一度も戻らず、1秒あたりの進みが1.0101以下。`DropWindow()` の前後で `Read` に段差がない（1e-9）。
- `"host role: follows a Reference peer and inherits its session"`: `Start(0)` の直後は `Ready == false`、`Serving == false`、`Session == 0`。セッション7・flags 0の応答を2つ渡すと `Role == Following`、`Session == 7`、`Serving == true`、`Flags == 0x01`（「副」なら `0x03`）。`RoleChanged` が1つ積まれ `IsFirst == true`。
- `"host role: becomes Reference alone after ProbeTime, and waits longer for a Following peer"`: 応答なしで `Tick(2.9)` はまだ未決、`Tick(3.0)` で `Reference`、`Session != 0`、`Flags == 0`（「副」なら `0x02`）、`Read(3.0)` が3.0（1e-9）。別の個体で、flags `0x01` の応答だけを渡し続けると `Tick(4.9)` まで未決、`Tick(5.0)` で `Reference`。
- `"host role: promotes after PromoteAfter without a valid reply and keeps session and time"`: `Following` にしたあと、flags `0x01` の応答とセッション8の応答だけを渡し続ける（有効ではない）。最後の有効な応答から0.9秒では `Following`、1.0秒で `Reference`、`Session == 7`。昇格の前後で `Read` を10msおきに読み、戻らず、10msごとの進みが9ms以上11ms以下。
- `"host role: sessions differ by a second or more, the younger series yields"`: セッション5で時刻100の `Reference`（「副」ではない）に、セッション7・時刻500・flags 0の応答を渡す。`Role == Following`、`Serving == false`、`Session` は5のまま。応答を続けて再取得が終わると `Session == 7`、`Serving == true`、`Read` が相手の時刻（1ms以内）。逆に自分が時刻500・相手が100なら何も変わらない。再取得の途中で応答を1秒止めると、`Reference`・セッション5に戻り `Serving == true`。
- `"host role: same session, the secondary yields without stepping time"`: セッション7で `Following` から昇格した「副」に、セッション7・flags 0・時刻が0.2秒進んだ応答を渡す。すぐ `Following`、`Serving == true`、`Session == 7`。応答を続ける間 `Read` は戻らず、1秒あたりの進みが1.0101以下で、30秒以内に相手との差が1ms未満になる。「副」でない側は同じ応答を受けても `Reference` のまま。セッションが違って差が1秒未満のときも「副」が譲る。
- `"host role: equal Secondary settings raise PeerConflict once and do not yield"`: 2台とも「副」でない設定で同じセッションの `Reference` の応答（flags 0）を渡し続ける。`PeerConflict` が1回だけ積まれ、`Reference` のまま。2台とも「副」（相手のflags `0x02`）でも同じ。

- [ ] **Step 2: テストを実行し、失敗を確かめる**

Run: `dotnet build LiteClockSync.sln -c Release`
Expected: `Packet` の7番目の引数、`ClockModel.Seed`、`HostRedundancy` がないためビルドエラー。

- [ ] **Step 3: `Packet` にflagsを足す**

`Encode` は `b[6] = Flags`。`TryDecode` は、`b[7] != 0` を捨て、要求（type 1）は `b[6] != 0` を捨て、応答（type 2）は `(b[6] & ~0x03) != 0` を捨てる。

- [ ] **Step 4: `ClockModel.Seed` と `DropWindow` を実装する**

`Seed` はセッションを設定し、測定の窓を空にし、`anchorLocal = local`、`anchorHost = host`、速度1、位相補正0、`Ready = true` にする。`DropWindow` は測定の窓だけを空にする。窓が空でも `Ready` の間は、次に十分な測定が集まった時点で、今の読みから最大1%の速度差で寄せる（既存の位相補正の経路を使う）。

- [ ] **Step 5: `HostRedundancy.cs` を実装する**

上の規則のとおり。時計のモデルは `ClockModel` を使い、別のセッションIDへ移る間だけ2つ目の `ClockModel` を持つ。

- [ ] **Step 6: テストを実行し、通ることを確かめる**

Run: `dotnet build LiteClockSync.sln -c Release` のあと `dotnet run --project tests/LiteClockSync.Tests -c Release --no-build`
Expected: 既存の40項目と新しい8項目がすべて `PASS`。最後の行は `All 48 tests passed.`

- [ ] **Step 7: コミット**

```bash
git add packages/com.liteclocksync.core/Runtime/TimeAndWire.cs packages/com.liteclocksync.core/Runtime/SynchronizedClock.cs packages/com.liteclocksync.core/Runtime/HostRedundancy.cs packages/com.liteclocksync.core/Runtime/HostRedundancy.cs.meta tests/LiteClockSync.Tests/RedundancyTests.cs tests/LiteClockSync.Tests/Program.cs
git commit -m "feat(core): add LCSP role flags and the host role rules"
```

（`src/LiteClockSync/LiteClockSync.csproj` を変えた場合はそれも足す。以下のタスクも同じ。）

---

### Task 2: Clockのホストに相手を設定できるようにする

**Files:**
- Modify: `packages/com.liteclocksync.core/Runtime/LiteClockSyncHost.cs`
- Test: `tests/LiteClockSync.Tests/RedundancyTests.cs`

**Interfaces:**
- Consumes: Task 1の `Packet.Flags`、`HostOptions`、`HostRole`、`HostRoleChangedEventArgs`、`HostRedundancy`。
- Produces:

```csharp
public sealed class LiteClockSyncHost : IDisposable
{
    public static LiteClockSyncHost Start(IPEndPoint endpoint, HostOptions options);   // すぐに返る
    public IPEndPoint? Peer { get; }
    public bool Secondary { get; }
    public HostRole Role { get; }                 // 相手なしは常に Reference。準備前は Following
    public bool IsReady { get; }                  // 相手なしは常に true
    public Task WaitForReadyAsync(CancellationToken cancellationToken = default);
    public bool TryRead(out double seconds, out ulong sessionId, out HostRole role);   // 時刻・セッションID・役割を1回で読む。準備前は false
    public event EventHandler<HostRoleChangedEventArgs>? RoleChanged;
    public event EventHandler? PeerConflict;
    // SessionId: 準備前は0。Now: 準備前は InvalidOperationException
}
```

- 相手なし（`Start(endpoint)` と、`Peer == null` の `Start(endpoint, options)`）は、今のコードの経路をそのまま通す。スレッドもソケットも増やさない。
- 相手あり: 相手へ問い合わせる専用のスレッドと、相手に接続したソケットを1つ足す。役割にかかわらず `PollInterval` ごとに問い合わせ、応答待ちは `PollInterval` まで。受けた応答を `HostRedundancy.OnPeerReply` に渡し、20ms以内の間隔で `Tick` を呼ぶ。`HostRedundancy` は1つのロックで守る。
- 要求への応答: `Serving` の間だけ答える。T2とT3は `HostRedundancy.Read` の値、セッションIDとflagsも `HostRedundancy` から取る。
- 相手のソケットの一時的な失敗（`ConnectionReset`、`ConnectionRefused`、`HostUnreachable`、`NetworkUnreachable`、`TimedOut`）は捨てて続ける。
- `Dispose` は両方のスレッドを止める。`Completion` は両方の終了を待つ。

- [ ] **Step 1: 失敗するテストを書く**

補助: `FastHost(peer, secondary)` は `ProbeTime = 300ms`、`PromoteAfter = 300ms`、`PollInterval = 40ms` の `HostOptions` を返す。`RawReply(endpoint)` は、UDPで要求を1つ送り、応答の48バイトを返す（1秒で応答がなければ null）。2台のホストは、先に `UdpClient` で空きポートを2つ確保して閉じ、そのポートを互いの `Peer` に渡して起動する。

- `"host without a peer answers exactly as before"`: `Start(endpoint)` と `Start(endpoint, new HostOptions())` の両方で、`IsReady == true`、`Role == Reference`、`RawReply` の6・7バイト目が0、セッションIDが `SessionId` と同じ。`new HostOptions { Secondary = true }` は `ArgumentException`。
- `"host with an absent peer becomes Reference after ProbeTime and keeps polling"`: 相手のポートに誰もいない状態で起動する。起動直後は `IsReady == false`、`RawReply` が null、`Now` が `InvalidOperationException`、`TryRead` が false。`WaitForReadyAsync` が2秒以内に終わり、`Role == Reference`、`RawReply` のflagsが0。そのあと1秒たっても `Completion.IsCompleted == false`。
- `"standby follows the primary with the same session and the Following flag"`: 主（相手を設定、「副」ではない）を起動して準備を待ち、予備（「副」）を起動する。予備が `Following`、`SessionId` が主と同じ、予備の `RawReply` の6バイト目が `0x03`、主の `RawReply` の6バイト目が `0x00`。`Math.Abs(standby.Now - primary.Now) < 0.02`。
- `"standby promotes when the primary stops, and the restarted primary follows it"`: 上の状態から主を破棄する。予備が2秒以内に `Reference` になり、`SessionId` は変わらず、`RoleChanged` が `Following → Reference` で1回出る。破棄の前から昇格の後まで予備の `Now` を10msおきに読み、戻らない。同じポートで主を起動し直すと、主が `Following`・同じ `SessionId` になり、予備は `Reference` のまま。
- `"two hosts started together settle on one Reference and one session"`: 2台を続けて起動する。5秒以内に、片方が `Reference`、もう片方が `Following` で、`SessionId` が同じになる。`Reference` は「副」でない側。
- `"host survives a throwing RoleChanged handler and Dispose from inside a handler"`: `RoleChanged` で例外を投げても役割の切り替えが続く。別の個体で、ハンドラーの中から `Dispose` を呼んでも `Completion` が2秒以内に終わる。

- [ ] **Step 2: テストを実行し、失敗を確かめる**

Run: `dotnet build LiteClockSync.sln -c Release`
Expected: `Start(endpoint, options)` などがないためビルドエラー。

- [ ] **Step 3: `LiteClockSyncHost` を実装する**

上の「Produces」と箇条書きのとおり。

- [ ] **Step 4: テストを実行し、通ることを確かめる**

Run: ビルドのあとテストを3回続けて実行する。
Expected: 3回とも `All 54 tests passed.`

- [ ] **Step 5: コミット**

```bash
git add packages/com.liteclocksync.core/Runtime/LiteClockSyncHost.cs tests/LiteClockSync.Tests/RedundancyTests.cs
git commit -m "feat(core): let a clock host follow a peer and promote when it stops"
```

---

### Task 3: Clockのクライアントに候補を複数渡せるようにする

**Files:**
- Create: `packages/com.liteclocksync.core/Runtime/HostSelector.cs`（＋ `.meta`）
- Modify: `packages/com.liteclocksync.core/Runtime/LiteClockSyncClient.cs`、`packages/com.liteclocksync.core/Runtime/SynchronizedClock.cs`（`SynchronizedClock` から `DropWindow` を呼べるようにする）
- Test: `tests/LiteClockSync.Tests/RedundancyTests.cs`

**Interfaces:**
- Consumes: Task 1の `Packet.Flags`、`ClockModel.DropWindow`、`HostRole`。
- Produces:

```csharp
// ClientOptions に足す
public TimeSpan FailoverAfter { get; set; } = TimeSpan.FromSeconds(1);        // PollInterval×2 以上、1時間以下
public TimeSpan StandbyPollInterval { get; set; } = TimeSpan.FromSeconds(1);  // 10ms〜1分
// 上の2つの検証は、候補が2つ以上のときだけ行う

public sealed class HostCandidateStatus
{
    public IPEndPoint EndPoint { get; }
    public bool IsCurrent { get; }
    public bool Responding { get; }            // 最後の応答から StandbyPollInterval×3 以内（現在のホストは FailoverAfter 以内）
    public ulong SessionId { get; }            // 応答を受けていなければ0
    public HostRole Role { get; }              // 最後の応答のflagsから
    public bool Secondary { get; }
    public double SecondsSinceReply { get; }   // 応答を受けていなければ正の無限大
}
public sealed class CurrentHostChangedEventArgs : EventArgs
{ public IPEndPoint Previous { get; } public IPEndPoint Current { get; } public bool SameSession { get; } }

public sealed class LiteClockSyncClient
{
    public static LiteClockSyncClient Connect(IEnumerable<IPEndPoint> hosts, ClientOptions? options = null);  // 空・null要素・重複・アドレスファミリーの混在は ArgumentException
    public IPEndPoint CurrentHost { get; }
    public int CurrentHostIndex { get; }
    public IReadOnlyList<HostCandidateStatus> Hosts { get; }    // 渡した順
    public event EventHandler<CurrentHostChangedEventArgs>? CurrentHostChanged;
}

internal sealed class HostSelector      // スレッドセーフではない。時刻は引数（秒）
{
    public HostSelector(int count, double failoverAfter, double standbyPollInterval);
    public int Current { get; }
    public void Start(double local);
    public void OnReply(int index, double local, ulong session, byte flags);
    public bool Tick(double local, ulong modelSession, out int previous);   // 切り替えたら true
    public HostCandidateStatus Status(int index, IPEndPoint endPoint, double local);
}
```

`HostSelector` の規則: 現在のホストは最初は0番。現在のホストの最後の応答（なければ `Start` の時刻）から `failoverAfter` を超え、ほかに応答している候補（最後の応答から `standbyPollInterval × 3` 以内）があれば移る。移る先は、セッションIDが `modelSession` と同じ候補のうち番号の小さいもの、なければ応答している候補のうち番号の小さいもの。応答している候補がなければ動かない。元のホストが応答を再開しても戻らない。

クライアントの動き:

- 候補ごとに接続済みのソケットを持ち、1つのスレッドで全部を回す。現在のホストへは `PollInterval` ごと、ほかの候補へは `StandbyPollInterval` ごとに問い合わせる。**ある候補の応答待ちで、ほかの候補への送信と受信を遅らせない。**
- モデルに入れるのは現在のホストの応答だけ。ほかの候補の応答は `HostSelector.OnReply` に渡すだけ。
- 切り替えたとき、移った先の最後の応答のセッションIDがモデルと同じなら、測定の窓だけを捨てる（`DropWindow`）。違えば何もしない（次の測定で、今のホスト再起動と同じく再取得になる）。そのあと `CurrentHostChanged` を出す。
- 同じセッションIDでの切り替えの前後で、`StaleAfter` を超えていなければ `Clock.Status.State` は `Synchronized` のまま（測定の窓が空になったことで `Holdover` にしない）。
- 候補が1つのとき（`Connect(host, options)` を含む）は、今と同じ動きをする。

- [ ] **Step 1: 失敗するテストを書く**

- `"host selector: fails over to a responding candidate and never returns on its own"`: 候補2つ、`failoverAfter = 1`、`standbyPollInterval = 1`。0番が応答している間は `Tick` が false。0番の最後の応答から0.9秒では false、1.0秒を超え、1番が応答していれば true で `Current == 1`、`previous == 0`。そのあと0番が応答を再開しても `Current == 1` のまま。1番も応答していなければ、何秒たっても動かない。
- `"host selector: prefers a candidate on the same session"`: 候補3つ。1番はセッション8、2番はセッション7で応答し、`modelSession = 7`。0番が途絶えると `Current == 2`。2番が応答していなければ `Current == 1`。
- `"host selector: starts at the first candidate and moves on if it never answers"`: 0番が一度も応答せず、1番が応答している。`Start(0)` から1秒を超えると `Current == 1`。
- `"client moves to the standby with the same session and no step in time"`: Task 2の主と予備を起動し、`Connect(new[] { primary, standby }, FastFailover())` でつなぐ（`FastFailover()` は `PollInterval = 40ms`、`ResponseTimeout = 150ms`、`MinimumSamples = 2`、`FailoverAfter = 300ms`、`StandbyPollInterval = 100ms`）。同期のあと `Hosts[1].Responding == true`、`Hosts[1].Role == Following`、`Hosts[0].IsCurrent == true`。主を破棄し、破棄の前から切り替えの1秒後まで、5msおきに `Clock.Now` と `Stopwatch` の経過を記録する。`CurrentHostChanged` が1回だけ出て `SameSession == true`、`CurrentHostIndex == 1`、`Clock.Status.SessionId` は変わらない。記録した全区間で `Clock.Now` は戻らず、隣り合う2点の進みと `Stopwatch` の進みの差が5ms未満。この間 `Clock.Status.State` は `Synchronized` のまま。主を同じポートで起動し直して1秒待っても `CurrentHostIndex == 1` のまま、`Hosts[0].Responding == true`。
- `"client with one candidate behaves as before, and waits in Holdover when nothing answers"`: `Connect(new[] { host })` と `Connect(host)` の両方で、同期し、`Hosts.Count == 1`、`CurrentHostIndex == 0`。候補2つで両方のホストを破棄すると、`Holdover` になり、`CurrentHostIndex` は変わらず、`Clock.Now` が進み続ける。`new ClientOptions { PollInterval = TimeSpan.FromSeconds(5), StaleAfter = TimeSpan.FromSeconds(30) }` で `Connect(host, options)` が例外を出さない。同じオプションで候補2つは `ArgumentOutOfRangeException`。
- `"a dead standby does not slow sampling of the current host"`: 2番目の候補を、誰もいないポートにする。`FastFailover()` で1.5秒動かし、`Clock.Status.AcceptedSamples` が25以上（40msごとなので、遅れがなければ約37）。

- [ ] **Step 2: テストを実行し、失敗を確かめる**

Run: `dotnet build LiteClockSync.sln -c Release`
Expected: `HostSelector`、`Connect(IEnumerable<IPEndPoint>, …)` などがないためビルドエラー。

- [ ] **Step 3: `HostSelector.cs` を実装する**

- [ ] **Step 4: `LiteClockSyncClient` を実装する**

- [ ] **Step 5: テストを実行し、通ることを確かめる**

Run: ビルドのあとテストを3回続けて実行する。
Expected: 3回とも `All 60 tests passed.`

- [ ] **Step 6: コミット**

```bash
git add packages/com.liteclocksync.core/Runtime/HostSelector.cs packages/com.liteclocksync.core/Runtime/HostSelector.cs.meta packages/com.liteclocksync.core/Runtime/LiteClockSyncClient.cs packages/com.liteclocksync.core/Runtime/SynchronizedClock.cs tests/LiteClockSync.Tests/RedundancyTests.cs
git commit -m "feat(core): let a clock client fail over between host candidates"
```

---

### Task 4: Timelineのホストが相手の状態を写す

**Files:**
- Create: `packages/com.liteclocksync.timeline/Runtime/TimelineRedundancy.cs`（＋ `.meta`）
- Modify: `packages/com.liteclocksync.timeline/Runtime/TimelineHost.cs`
- Test: `tests/LiteClockSync.Tests/RedundancyTests.cs`

**Interfaces:**
- Consumes: Task 2の `LiteClockSyncHost.Peer`、`TryRead(out seconds, out sessionId, out role)`。既存の `TimelineState`、`TimelinePacket`。
- Produces:

```csharp
public sealed class TimelineHost
{
    public static TimelineHost Start(LiteClockSyncHost clock, IPEndPoint endpoint, IPEndPoint peer, FrameRate rate, long startFrame = 0);
    public bool IsWritable { get; }                       // 相手なしは常に true
    public event EventHandler<bool>? WritableChanged;     // 引数は新しい IsWritable
    public bool TryRead(out TimelinePosition position);   // 配る状態がない間は false
    // Play・Stop・Locate・SetFrameRate: 書き込めない間は InvalidOperationException
    // Report: 書き込めない間は何もしない
    // Position・CurrentFrame・Playing・FrameRate: 配る状態がない間は InvalidOperationException
}

internal sealed class TimelineRedundancy     // スレッドセーフではない
{
    public const ulong RevisionStep = 1_000_000;
    public TimelineRedundancy(FrameRate rate, long startFrame, Func<ulong> newInstance);
    public bool HasState { get; }            // クライアントに配る状態があるか
    public TimelineState State { get; }
    public bool IsWritable { get; }
    // 次の3つは、配る状態か IsWritable が変わったら true を返す
    public bool OnClock(bool ready, HostRole role, ulong session, double now);
    public bool OnPeerState(TimelineState peer);
    public bool Write(bool playing, FrameRate rate, long anchorFrame, double anchorHostSeconds);  // 書き込めなければ InvalidOperationException
}
```

`TimelineRedundancy` の規則（`session` はClockのセッションID）:

- Clockが準備前、または `Following`: 書き込めない。相手の状態のうち、Clockのセッションが `session` と同じものを写す（インスタンスが違えば採用、同じなら改訂番号が大きければ採用）。写した状態をそのまま配る。
- 写す状態を一度も受けていない間は `HasState == false`。
- `Reference` になった: 写した状態があれば、インスタンスを変えず、改訂番号に `RevisionStep` を足して自分の状態にする。なければ、新しいインスタンス・改訂番号1・停止中・`startFrame`・`now` を基準にした状態で始める。書き込めるようになる。
- 書き込める間に、相手の状態が同じセッション・同じインスタンスで改訂番号が自分以上なら、自分の内容を保ったまま改訂番号を相手より `RevisionStep` 大きくする。
- 書き込める状態から `Following` に回った: 書き込めなくなる。相手の状態（同じセッション・同じインスタンス）の改訂番号が、自分が配った最大の改訂番号を超えるまでは、自分の最後の状態を配り続ける。超えたら写し始める。相手のインスタンスが違えば、すぐ写す。
- Clockのセッションが変わった: 持っている状態を捨て、`HasState == false` に戻る（`Reference` なら上の「なければ」の規則で始める）。

`TimelineHost` の動き:

- `peer` を渡す `Start` は、`clock.Peer == null` なら `ArgumentException`。`peer` を渡さない `Start` は、`clock.Peer != null` なら `ArgumentException`。相手なしは今のコードの経路をそのまま通す。
- 相手あり: 相手に接続したソケットと専用のスレッドを1つ足す。役割にかかわらず250msごとに相手へ問い合わせ、相手からの状態パケット（応答と即時通知）を `OnPeerState` に渡す。20ms以内の間隔で `clock.TryRead` を読んで `OnClock` に渡す。
- 配る状態が変わったら、既存の即時通知（0・10・30ms）を自分のクライアントへ送る。`IsWritable` が変わったら `WritableChanged` を出す。
- `HasState == false` の間は、問い合わせに応答しない。問い合わせてきた相手は覚える（状態ができたときに通知が届くようにする）。

- [ ] **Step 1: 失敗するテストを書く**

純粋なクラスのテスト（`S(session, instance, revision, frame)` は停止中・30fpsの `TimelineState` を作る補助）:

- `"timeline redundancy: mirrors the peer state and refuses writes"`: `OnClock(true, Following, 7, 10)` のあと `HasState == false`、`IsWritable == false`、`Write` は `InvalidOperationException`。`OnPeerState(S(7, 3, 5, 100))` で true、`State` がインスタンス3・改訂番号5・フレーム100。改訂番号4は無視、改訂番号6は採用。セッション8の状態は無視。
- `"timeline redundancy: promotion keeps the instance and jumps the revision"`: 上のあと `OnClock(true, Reference, 7, 11)` で `IsWritable == true`、インスタンス3、改訂番号1,000,006、内容は同じ。`Write` のあと改訂番号1,000,007。一度も写さずに昇格した個体は、新しいインスタンス・改訂番号1・`startFrame`。
- `"timeline redundancy: revisions never go back after both hosts were writable"`: 2つの個体AとBを、同じ状態（インスタンス3・改訂番号5）から両方 `Reference` にする。Aで2回、Bで5回 `Write` する。Bの状態をAに渡すと、Aの改訂番号がBより1,000,000大きくなり、Aの内容は変わらない。Bを `Following` にする。Aの古い状態（Bの最大より小さい改訂番号）をBに渡しても、Bは自分の最後の状態を配り続ける。Aの新しい状態を渡すと、Bはそれを配る。Bが配った状態の改訂番号を順に記録し、一度も下がらない。そのあとAで `Write` した状態をBに渡すと、Bが採用する。
- `"timeline redundancy: a new clock session drops the state"`: 写している個体に `OnClock(true, Following, 9, 20)` を渡すと `HasState == false`。

ループバックのテスト（Task 2の `FastHost` で主と予備のClockを起動し、それぞれにTimelineのホストを載せる。クライアントは既存の `TimelineClient.Connect(clock, host, options)` で予備に直接つなぐ。Clockのクライアントは `Connect(standbyClockEndpoint, FastClock())`）:

- `"standby timeline mirrors the primary, relays pushes and refuses writes"`: 主で `Locate(500)` と `Play()`。予備の `TryRead` が true になり、`IsWritable == false`、`standby.Play()` は `InvalidOperationException`、`standby.Report(true, 0, 0)` は例外を出さず状態も変わらない。予備につないだクライアント（`SlowPoll()`）が同期したあと、主で `Stop()` を呼ぶと、クライアントの `TimelineChanged` が500ms以内に出る。クライアントの `Status.Revision` は主の改訂番号と同じ。
- `"standby timeline answers nothing until it has mirrored a state"`: 予備のClockだけを起動し（主はいない）、予備のTimelineのホストへUDPで問い合わせを送る。Clockが `Reference` になるまで応答がなく、`TryRead` が false、`Position` が `InvalidOperationException`、`Report(true, 0, 0)` は例外を出さない。`Reference` になったあとは応答があり、`IsWritable == true`、`WritableChanged` が true で1回出ている。
- `"timeline host rejects a mismatched clock"`: 相手なしのClockに `peer` つきの `Start` は `ArgumentException`。相手ありのClockに `peer` なしの `Start` も `ArgumentException`。

- [ ] **Step 2: テストを実行し、失敗を確かめる**

Run: `dotnet build LiteClockSync.sln -c Release`
Expected: `TimelineRedundancy`、`peer` つきの `Start` などがないためビルドエラー。

- [ ] **Step 3: `TimelineRedundancy.cs` を実装する**

- [ ] **Step 4: `TimelineHost` を実装する**

- [ ] **Step 5: テストを実行し、通ることを確かめる**

Run: ビルドのあとテストを3回続けて実行する。
Expected: 3回とも `All 67 tests passed.`

- [ ] **Step 6: コミット**

```bash
git add packages/com.liteclocksync.timeline/Runtime/TimelineRedundancy.cs packages/com.liteclocksync.timeline/Runtime/TimelineRedundancy.cs.meta packages/com.liteclocksync.timeline/Runtime/TimelineHost.cs tests/LiteClockSync.Tests/RedundancyTests.cs
git commit -m "feat(timeline): let a standby timeline host mirror its peer and take over"
```

---

### Task 5: Timelineのクライアントに候補を複数渡せるようにする

**Files:**
- Modify: `packages/com.liteclocksync.timeline/Runtime/TimelineClient.cs`
- Test: `tests/LiteClockSync.Tests/RedundancyTests.cs`

**Interfaces:**
- Consumes: Task 3の `LiteClockSyncClient.Hosts`、`CurrentHostIndex`。Task 4のTimelineのホスト。
- Produces:

```csharp
public static TimelineClient Connect(LiteClockSyncClient clock, IEnumerable<IPEndPoint> hosts, TimelineClientOptions? options = null);
// hosts の数が clock.Hosts.Count と違う、空、null要素、アドレスファミリーの混在は ArgumentException
```

- 候補ごとに接続済みのソケットを持ち、全候補に `PollInterval` ごとに問い合わせる（即時通知の宛先に残るため）。
- 受けた状態パケットは、受けた時点の `clock.CurrentHostIndex` と同じ番号の候補のものだけを、既存の採用規則に渡す。ほかの候補のものは捨て、「最後に受けた時刻」も更新しない。
- 候補が1つのとき（`Connect(clock, host, options)` を含む）は、今と同じ動きをする。

- [ ] **Step 1: 失敗するテストを書く**

`Pair()` は、Task 2の主と予備のClock、それぞれのTimelineのホスト、候補2つのClockのクライアント（`FastFailover()`）、候補2つのTimelineのクライアント（`Poll(40)`）を起動して返す補助。

- `"timeline client keeps its position within a frame when the primary stops"`: 主で `Locate(1000)`、`Play()`。クライアントが `Locked` になったら、主のClockとTimelineを破棄する。破棄の前から2秒間、10msおきに `TryRead` の `ExactFrame` と `Stopwatch` の経過を記録する。全区間で `TryRead` が true、`ExactFrame` は戻らず、最初の点から30fpsで進んだ場合の値との差が1フレーム未満。Clockのクライアントの `CurrentHostIndex == 1` になったあと、Timelineのクライアントは `Locked`。`TimelineChanged` の `IsFirst` は、破棄のあと一度も true にならない。
- `"a promoted standby accepts operations and the client adopts them"`: 上の続き。予備の `IsWritable == true` を待ち、`standby.Locate(5000)`。クライアントの位置が1秒以内に5000付近（再生中なので5000以上5060未満）になり、`Status.Revision` が1,000,000より大きい。
- `"a restarted primary mirrors the standby and the client never jumps to the start frame"`: 上の続き。主のClockとTimelineを同じポートで、`startFrame = 0` で起動し直す。主の `TryRead` が true になるまで待ち、主の `IsWritable == false`、主の状態の改訂番号が予備と同じ。この間クライアントの位置を10msおきに読み、4000未満になることがない。Clockのクライアントは `CurrentHostIndex == 1` のまま。
- `"timeline client ignores states from the candidate that is not current"`: 主と予備の代わりに、相手なしのClockとTimelineのホストを2組起動する（別々のセッション）。候補2つでつなぎ、1番のTimelineのホストで `Locate(9000)` を何度か呼ぶ。クライアントの位置は0番のホストのまま変わらない。
- `"timeline client rejects a candidate list that does not match the clock"`: Clockの候補が2つでTimelineの候補が1つ、またはその逆は `ArgumentException`。空の一覧も `ArgumentException`。

- [ ] **Step 2: テストを実行し、失敗を確かめる**

Run: `dotnet build LiteClockSync.sln -c Release`
Expected: `Connect(clock, IEnumerable<IPEndPoint>, …)` がないためビルドエラー。

- [ ] **Step 3: `TimelineClient` を実装する**

- [ ] **Step 4: テストを実行し、通ることを確かめる**

Run: ビルドのあとテストを3回続けて実行する。
Expected: 3回とも `All 72 tests passed.`

- [ ] **Step 5: コミット**

```bash
git add packages/com.liteclocksync.timeline/Runtime/TimelineClient.cs tests/LiteClockSync.Tests/RedundancyTests.cs
git commit -m "feat(timeline): let a timeline client follow the clock's current host"
```

---

### Task 6: デモ

**Files:**
- Modify: `samples/LiteClockSync.Timecode/Program.cs`

**Interfaces:**
- Consumes: Task 2〜5の公開API。

引数を次の形にする。今の書き方（`host [bind-ip] [start] [fps]`、`client <host-ip>`）はそのまま動く。

```
host [bind-ip=0.0.0.0] [start=01:00:00:00] [fps=30] [peer-ip] [primary|secondary]
client <host-ip> [second-host-ip]
```

- `peer-ip` を渡すと、Clockの相手を `peer-ip:45880`、Timelineの相手を `peer-ip:45881` にする。5番目の引数は既定 `primary`、`secondary` なら `Secondary = true`。`peer-ip` なしで5番目の引数を渡すとエラー。
- ホストの表示に役割（`Reference` / `Following`、準備前は `Probing`）と、書き込めるかどうかを足す。写す状態がない間はタイムコードの代わりに `--:--:--:--` を出す。書き込めない間のSpaceとRは「このホストはいま操作できない」と1行出すだけにする。`RoleChanged`、`WritableChanged`、`PeerConflict` を受けたら1行出す。
- クライアントの表示に現在のホスト（1番目か2番目か）と、もう一方の候補が応答しているかを足す。`CurrentHostChanged` を受けたら1行出す。
- 使い方の文と、冒頭の注意書きに、2台構成の例と「元のホストが復帰しても自動では戻らない」を足す。

- [ ] **Step 1: 実装する**

- [ ] **Step 2: このPCの中で動かして確かめる**

デモは既定ポートを使うので、1台のPCでは2台のホストを同時に動かせない。次の2つを確かめる。exeを直接動かすとこのPCのファイアウォールが受信を止めることがあるので、`dotnet <dll>` で動かす。

Run: `dotnet samples/LiteClockSync.Timecode/bin/Release/net8.0/LiteClockSync.Timecode.dll host 127.0.0.1 01:00:00:00 30 127.0.0.2 primary`（出力をファイルへ向け、5秒後に止める）
Expected: 最初の約3秒は `Probing`、そのあと `Reference` と書き込める表示、タイムコードが `01:00:00:00` から出る。

Run: 同じホストを動かしたまま `… client 127.0.0.1 127.0.0.2`（5秒後に止める）
Expected: 現在のホストが1番目、2番目は応答なしの表示で、タイムコードが出る。

2台のPCでの切り替えは、このタスクでは確かめない（Task 7の文書に未検証として書く）。

- [ ] **Step 3: コミット**

```bash
git add samples/LiteClockSync.Timecode/Program.cs
git commit -m "feat(sample): show host role and failover in the timecode demo"
```

---

### Task 7: 文書とバージョン

**Files:**
- Modify: `docs/protocol.md`、`docs/timeline-protocol.md`、`docs/validation.md`、`README.md`、`README.ja.md`、`README.en.md`、`CHANGELOG.md`、`packages/com.liteclocksync.core/README.md`、`src/LiteClockSync/PACKAGE-README.md`、`packages/com.liteclocksync.timeline/README.md`、`src/LiteClockSync.Timeline/PACKAGE-README.md`、`packages/com.liteclocksync.core/package.json`、`packages/com.liteclocksync.timeline/package.json`、`src/LiteClockSync/LiteClockSync.csproj`、`src/LiteClockSync.Timeline/LiteClockSync.Timeline.csproj`、`docs/superpowers/specs/2026-12-06-redundancy-design.md`（状態の行と、この計画の「決めたこと」の反映）

書く内容:

- `docs/protocol.md`: パケットの表の6バイト目をflagsにする（応答のbit 0とbit 1、要求では0）。新しい節「ホストの冗長化」に、役割、設定（互いを相手にする・片方を「副」にする）、起動・昇格・復帰・衝突の解消の規則、時刻の条件、クライアントの候補と切り替えの規則、既定値を書く。「範囲と拡張」の「フェイルオーバーはv1に含まない」を、2台までのホストの冗長化を含む、に改める。0.2.0以前のクライアントは `Following` のホストと「副」のホストの応答を捨てることを書く。
- `docs/timeline-protocol.md`: 新しい節「ホストの冗長化」に、写す規則、書き込みの可否、昇格と追い越しで改訂番号を1,000,000進めること、クライアントが対になる候補だけを採用することを書く。instanceの意味が「Timelineの系列」に広がったことを書く。「範囲と拡張」の同じ文を改める。
- 両方の文書に、設計書の「限界」の6項目のうち該当するものを書く（2台の間の回線だけが切れた場合、約1秒の欠落での誤った昇格、直前の変更が届いていない場合、予備につないだクライアントの誤差、ループバックの結果は同一PCのもの）。
- README（3つ）: 2台構成の使い方（ホスト側とクライアント側のコード例を1つずつ）、操作の出し先はアプリが `RoleChanged` と `WritableChanged` を受けて決めること、復帰しても自動では戻らないこと、限界、スイッチャーへの送信は別のアダプタで行うこと。「Not implemented」の一覧から host failover を外し、3台以上・自動発見・認証は対象外のままと書く。
- `docs/validation.md`: テストの数と項目の一覧を実際の数に合わせる。ループバックで測った値（昇格までの時間、切り替え前後の時刻の段差の最大値、位置のずれの最大値）を、テストを3回動かした出力から書く。未検証の一覧に、別PC間の切り替え、2台の間の回線だけを切った場合、Unityでの動作、デモの2台構成を足す。テストの許容幅は性能の仕様ではないと書く。
- `CHANGELOG.md` の「0.3.0 — 未リリース」に、コアとTimeline層の変更を足す。Heartbeat層の項目にある「コアとTimeline層のコードと通信形式は変更していません」は、Heartbeat層の追加に限った説明だと分かる書き方に直す。
- バージョンを0.3.0にする（Global Constraintsのとおり）。
- 設計書の状態の行を「2と3は `feature/host-redundancy` ブランチで実装した」に直し、この計画の「決めたこと」の11（写す側に回ったときの自分の状態）を設計書の本文に反映する。

- [ ] **Step 1: 文書を書き、バージョンを上げる**

- [ ] **Step 2: 確かめる**

Run: `cmp README.md README.ja.md`
Expected: 出力なし（同じ内容）。

Run: `git grep -n "フェイルオーバーはv1に含まない"`
Expected: 一致なし。

Run: ビルドとテスト。
Expected: `All 72 tests passed.`（数が違えば、`docs/validation.md` と `CHANGELOG.md` の数を実際の値に合わせる）

Run: `dotnet pack src/LiteClockSync -c Release --no-build -o artifacts/packages` と `dotnet pack src/LiteClockSync.Timeline -c Release --no-build -o artifacts/packages`
Expected: `LiteClockSync.0.3.0.nupkg` と `LiteClockSync.Timeline.0.3.0.nupkg` ができる（`artifacts/` はコミットしない）。

- [ ] **Step 3: コミット**

```bash
git add docs/protocol.md docs/timeline-protocol.md docs/validation.md README.md README.ja.md README.en.md CHANGELOG.md packages/com.liteclocksync.core/README.md src/LiteClockSync/PACKAGE-README.md packages/com.liteclocksync.timeline/README.md src/LiteClockSync.Timeline/PACKAGE-README.md packages/com.liteclocksync.core/package.json packages/com.liteclocksync.timeline/package.json src/LiteClockSync/LiteClockSync.csproj src/LiteClockSync.Timeline/LiteClockSync.Timeline.csproj docs/superpowers/specs/2026-12-06-redundancy-design.md
git commit -m "docs: describe host redundancy and bump core and timeline to 0.3.0"
```

---

## 設計書のテスト項目との対応

| 設計書の番号 | 確かめるタスク |
|---|---|
| 7（相手なしの応答が今と同じ） | Task 1（バイト列）、Task 2 |
| 8（`Following`・同じセッションID・flags） | Task 1、Task 2 |
| 9（昇格・セッションIDが変わらない・時刻が戻らない） | Task 1、Task 2 |
| 10（クライアントの切り替え・段差なし） | Task 3 |
| 11（主の復帰・クライアントは動かない） | Task 2、Task 3 |
| 12（同時に起動） | Task 2 |
| 13（候補1つ・応答する候補なし） | Task 3 |
| 14（主がすぐ再起動） | Task 1（`Following` の応答だけなら待つ）、Task 2（再起動した主が追従する） |
| 15（`Following` に別のセッションIDの応答） | Task 1（有効ではない応答・昇格・あとから始まった系列が譲る） |
| 16（同じセッションIDで「副」が譲る・`PeerConflict`） | Task 1 |
| 17（写す・即時通知の中継） | Task 4 |
| 18（書き込みの例外・`Report` の無視） | Task 4 |
| 19（位置が1フレーム以内で続く） | Task 5 |
| 20（昇格後の操作） | Task 4、Task 5 |
| 21（復帰した主が写す・開始フレームへ飛ばない） | Task 4、Task 5 |
| 22（2台とも書き込めたあと・改訂番号が戻らない） | Task 4 |
