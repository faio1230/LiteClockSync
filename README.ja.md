# Lite Clock Sync

[![ビルドとテスト](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml/badge.svg)](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml)

[English README](README.en.md) · [MITライセンス原文](LICENSE) · [ライセンス参考訳](docs/license-ja.md)

LAN内のホストを基準に、複数のアプリケーションが共通の時間軸を使うための軽量なライブラリ。試作版 v0.2.0（Heartbeat層とホストの冗長化は未リリースの0.3.0で追加）。

純C# / .NET Standard 2.1。Windows・macOSのデスクトップアプリとUnityで共有する設計です。GPS、インターネット、専用NIC、OS時計の変更は必要ありません。時刻の交換にはNTPやPTPでも使われている4つのタイムスタンプによる往復測定を使います。

**試作段階です。** Lite Clock Sync（LCS）の本体はClock（共通時計）です。TimelineとHeartbeatは、必要なときに追加する機能です。

| 層 | 位置づけ | 役割 | 名前空間 / UPMパッケージ | 既定のUDPポート |
|---|---|---|---|---|
| Clock | 本体（コア） | ホストを基準にした共通時計を配る。2台のホストを互いの予備にもできる | `LiteClockSync` / `com.liteclocksync.core` | 45880 |
| Timeline | 追加の機能。Clockが必要 | Clockの上で、再生中かどうかと再生位置、フレームレートを配る | `LiteClockSync.Timeline` / `com.liteclocksync.timeline` | 45881 |
| Heartbeat | 追加の機能。Clockに依存せず、単独でも使える | 機器が動いているかを知らせ合い、停止を検知する | `LiteClockSync.Heartbeat` / `com.liteclocksync.heartbeat` | 45882 |

タイムコード（時:分:秒:フレーム）はTimelineの位置の表示形式の1つです。用途の例は、Unity、C#のアプリ、Unreal Engineなどでの同期再生です。LTC／MTCを受け取って変換するアプリと組み合わせれば、LTC／MTCの再生位置をLAN内の機器へ配って同期再生する用途にも使えます。LTC同期より高精度であるという比較検証は行っていません。

## 主な機能

- 外部の実行時ライブラリに依存しない純C#のコア。
- 明示的に指定した1台のホストに、複数のクライアントがそれぞれ同期。
- ホストの冗長化: 2台のホストを互いの予備にすると、片方が止まってもClockの時刻とTimelineの位置を配り続け、クライアントはもう一方へ移る。
- 48バイトの要求と48バイトの応答によるUDP時刻交換。
- 時刻差・周波数差の推定、遅延の大きい測定の除外、段階的な位相補正。
- 同期状態の取得と、セッションIDによるホスト再起動の検出。
- Timeline層（`LiteClockSync.Timeline`）: 共通時計の上で、再生中かどうか・位置・フレームレートを配り、各クライアントで同じタイムコードを求める。状態が変わるとホストからすぐに知らせる。
- Heartbeat層（`LiteClockSync.Heartbeat`）: 再生機などが一定間隔で小さなパケットを送り、受け手が相手ごとに`Alive`・`Stalled`・`Lost`を判定してイベントで知らせる。検知して知らせるだけで、切り替えはアプリが決める。
- コンソールサンプル、タイムコードのデモ、Heartbeatのデモ、JSONL測定ツール、Unity UPMパッケージ。

## すぐ試す

.NET 8 SDKを用意して、リポジトリを取得します。`global.json` は8.0.415以降の8.0 SDKを選択します。

```powershell
git clone https://github.com/faio1230/LiteClockSync.git
cd LiteClockSync
dotnet build LiteClockSync.sln -c Release
dotnet run --project tests/LiteClockSync.Tests -c Release --no-build
```

ホスト側:

```powershell
dotnet run --project samples/LiteClockSync.Console -c Release --no-build -- host 0.0.0.0
```

クライアント側（IPをホストのLAN内IPに変更）:

```powershell
dotnet run --project samples/LiteClockSync.Console -c Release --no-build -- client 192.168.1.10
```

同一PCなら`127.0.0.1`で試せます。サンプルを引数なしで起動すると、全IPv4インターフェースで待ち受けるホストになります。UDPポートは既定で`45880`。これはこのプロジェクトの暫定値で、IANA割当済みの専用ポートではありません。ポートは変更できます。ホスト側のファイアウォールは、使うネットワーク・相手に限定して受信を許可してください。

Windowsでは、ホスト側のファイアウォールで受信を許可していないと動かないことがあります。別のPCからpingは通るのに`Acquiring`のまま同期しないときは、まずこれを確かめてください。`dotnet run`で起動すると、プロセスは`dotnet.exe`ではなくサンプルの実行ファイル（`LiteClockSync.Console.exe`など）になり、初回に受信を許可するかの確認が出ます。この確認に答えないと受信がブロックされます。`dotnet.exe`の受信をすでに許可しているPCでは、ビルド後に次のようにDLLを指定して起動すると、プロセスが`dotnet.exe`になり、そのまま受信できます。

```powershell
dotnet samples/LiteClockSync.Console/bin/Release/net8.0/LiteClockSync.Console.dll
```

## C#から使う

`src/LiteClockSync/LiteClockSync.csproj`をプロジェクトから参照するか、後述の手順でローカルのNuGetパッケージを作成して使います。

```csharp
using System.Net;
using LiteClockSync;

// ホスト側。Nowはホストインスタンス作成からの経過秒。
using var host = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Any, 45880));
double hostSeconds = host.Now;
// アプリの動作中はホストを維持します。
// 終了時は host.Dispose(); await host.Completion; で終了を確認します。
```

```csharp
using System;
using System.Net;
using System.Threading;
using LiteClockSync;

using var client = LiteClockSyncClient.Connect(
    new IPEndPoint(IPAddress.Parse("192.168.1.10"), 45880));
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await client.WaitForSyncAsync(timeout.Token);

// 時刻とセッションを一緒に読む。ホスト再起動をまたぐ処理ではこちらを使用。
if (client.Clock.TryRead(out double seconds, out ClockStatus status)
    && status.State == SyncState.Synchronized)
{
    Console.WriteLine($"{status.SessionId:x16}: {seconds:F6}s / {status.State}");
}

client.Dispose();
await client.Completion; // バックグラウンド処理の終了と例外を観測する
```

`clock.Now`も使えます。同期前・ホスト再起動後の再取得中は`InvalidOperationException`、破棄後は`ObjectDisposedException`になります。`TryRead`ならこれらの状態でfalseを返します。`WaitForSyncAsync`のキャンセルは待機のみを中断し、クライアントの停止は`Dispose`で行います。ホスト・クライアントとも`Completion`に通信処理の致命的な例外を伝えます。

`TryRead`は`Holdover`中も時刻を返せます。最近の測定に基づく時刻が必要な処理では、上の例のように状態も確認してください。

## 時計の意味と状態

- `Now`はUTCではなく、ホストの経過秒。端末の`DateTime.Now`やUnityの`Time.time`は変更しません。
- `Acquiring`: 初期取得中。既定で4回の採用測定が必要です。
- `Synchronized`: 最近の測定を採用済み。精度保証や、補正が完全収束したという意味ではありません。
- `Holdover`: 既定で3秒間、測定が採用されていない状態。最後の時計モデルで時刻を進めますが、誤差は増え得ます。
- `Stopped`: 停止済み。
- 同じセッション内では補正時に時刻を戻さず、進行速度を調整します。
- ホストの再起動では`SessionId`が変わり、時刻の原点も変わります。前のセッションで予定したイベントは取り消すなど、アプリ側で扱ってください。
- PCのスリープ中に同期を維持する保証はありません。復帰時は状態を確認し、必要ならクライアントを作り直します。

`RoundTripSeconds`は最後に採用した通信の往復遅延、`FrequencyCorrectionPpm`は推定した周波数補正、`PhaseCorrectionSeconds`はモデルが要求する位相補正量です。これらは実測の同期誤差やその上限ではありません。`AcceptedSamples` / `RejectedSamples`は時計モデルへ渡った測定の累計で、無応答・形式不正・ID不一致はこの棄却数に含みません。

## Timeline: 再生位置を配る

`LiteClockSync.Timeline` は共通時計の上で「いまタイムコードのどこを再生しているか」をLAN内で配る層です。LTC／MTCで行っていたLAN内の同期再生を、この層の上に作ることを想定しています。ホストは「共通時計のこの時刻に、このフレームが始まる」という対応と、再生中かどうか、フレームレートを配ります。各クライアントは自分の共通時計の時刻からいまのフレームを計算します。

時計とは別のUDPポート（既定`45881`）を使います。クライアントは既定で250msごとに問い合わせ、ホストは状態が変わると、直近3秒以内に問い合わせてきたクライアントへすぐに知らせます。詳細は[タイムライン通信仕様](docs/timeline-protocol.md)を参照してください。

### デモ

ホスト側（開始位置とフレームレートは省略可）:

```powershell
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- host 0.0.0.0 01:00:00:00 30
```

引数は順番どおり（待ち受けるIP、開始位置、フレームレート）です。フレームレートを指定するときは開始位置も指定します。

クライアント側（IPをホストのLAN内IPに変更）:

```powershell
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- client 192.168.1.10
```

ホストはClock（UDP `45880`）とTimeline（UDP `45881`）を同時に起動し、停止中の状態でタイムコードを表示します。行の末尾には、直近3秒以内に問い合わせてきたクライアントの数を`clients 2`のように表示します。`Space`で再生と停止を切り替え、`R`で開始位置へ戻り、`Q`または`Ctrl+C`で終了します。クライアントはタイムコードと状態を表示し、`Ctrl+C`で終了します。起動から5秒たっても同期しないときは、ホストのIPとファイアウォールを確かめるよう標準エラー出力に1回だけ表示します。ホスト側のファイアウォールでは両方のポートの受信を許可してください。

- フレームレートは`24`、`25`、`30`、`60`、`29.97df`（29.97fpsドロップフレーム）から選びます。既定は`30`、開始位置の既定は`01:00:00:00`です。`29.97df`では、開始位置のフレームの前の区切りに`:`と`;`のどちらも使えます。
- キー操作にはネイティブのコンソールが必要です。入力をリダイレクトして起動すると、ホストはすぐに再生を始め、キーは読みません。
- 出力をリダイレクトすると、1秒に1行ずつ書き出します。
- デモは共通のタイムコードを表示するだけで、同期精度は測定しません。

### C#から使う

`src/LiteClockSync.Timeline/LiteClockSync.Timeline.csproj`を参照するか、後述の手順でローカルのNuGetパッケージを作成します。Timeline層はコアの`LiteClockSyncHost`・`LiteClockSyncClient`と組み合わせて使います。

```csharp
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

// ホスト側。ClockのホストとTimelineのホストを起動する。停止中・01:00:00:00から始める。
using var clock = LiteClockSyncHost.Start(new IPEndPoint(IPAddress.Any, 45880));
using var timeline = TimelineHost.Start(
    clock, new IPEndPoint(IPAddress.Any, 45881), FrameRate.Fps30, startFrame: 108000);

timeline.Play();   // Stop()、Locate(frame)、SetFrameRate(rate) も使える
string timecode = Timecode.Format(timeline.CurrentFrame, timeline.FrameRate);
```

```csharp
using System;
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

var hostIp = IPAddress.Parse("192.168.1.10");
using var clock = LiteClockSyncClient.Connect(new IPEndPoint(hostIp, 45880));
using var timeline = TimelineClient.Connect(clock, new IPEndPoint(hostIp, 45881));

// イベントは通信スレッドから呼ばれる。
timeline.StateChanged += (_, state) => Console.WriteLine($"state: {state}");
timeline.TimelineChanged += (_, e) => Console.WriteLine($"playing: {e.Playing}, jump: {e.FrameDelta} frames");

// 位置と状態を一緒に読む。位置を出せないときはfalse。例外は出さない。
if (timeline.TryRead(out TimelinePosition position, out TimelineStatus status))
{
    Console.WriteLine($"{position} {(position.Playing ? "PLAY" : "STOP")} {status.State}");
}
```

`TimelinePosition.ExactFrame`はフレームの中の端数を含む位置で（小数点以下を切り捨てると`Frame`）、ホスト側でも`TimelineHost.Position`で同じ形の位置を読めます。

終了時はTimeline、Clockの順に`Dispose`し、必要なら`Completion`を待ちます。Timelineのホスト・クライアントはClockのホスト・クライアントを破棄しません。

`Report(playing, frame, hostSecondsAtFrameStart)`は、LTC／MTCなど外部の再生系から位置を受け取る変換アプリ向けのメソッドです。「共通時刻`hostSecondsAtFrameStart`に`frame`が始まった」という意味で、毎フレーム呼んでかまいません。再生中かどうかが同じで、ずれが許容幅（`ReportToleranceFrames`、既定0.5フレーム）以内なら何もせず、クライアントへも知らせません。再生・停止が変わったときと、許容幅を超えたときだけ新しい状態として配ります。`hostSecondsAtFrameStart`が負、NaN、無限大のときは`ArgumentOutOfRangeException`を投げます。変換アプリ自体はこのリポジトリには含みません。

`TimelineChanged`は新しい状態を採用したとき、`StateChanged`は下の状態が変わったときに発生します。どちらも通信スレッドから呼ばれます。Unityなどで画面を更新する場合は、メインスレッドへ渡してください。ハンドラーの例外は無視され、通信は続きます。`TimelineChanged`の`FrameDelta`は同じ時刻で比べた新旧の位置の差（フレーム数）です。小さな補正か大きな移動かは利用側で判断します。

### Timelineの状態

- `Acquiring`: まだ位置を出せません。共通時計が同期していない、ホスト再起動後の再取得中、またはいまの時計セッションのタイムライン状態をまだ受け取っていない状態です。
- `Locked`: 状態を受け取っていて、最後に受けてから既定で3秒以内です。位置を出します。
- `Freewheel`: 既定で3秒を超えてホストから状態が届いていません。最後の状態で位置を計算し続けます。位置を出します。
- `NoSignal`: `FreewheelLimit`を設定していて、それを超えて状態が届いていません。位置を出しません。
- `Closed`: 破棄後、または通信処理が終了した後（`Completion`に例外）です。位置を出しません。

`Freewheel`と`NoSignal`は採用規則で採用した状態か、同じインスタンス・同じ改訂番号の状態を受けると`Locked`に戻ります（[タイムライン通信仕様](docs/timeline-protocol.md)）。`TryRead`は`Locked`と`Freewheel`のときだけtrueを返します。ホストが停止中の状態を送った場合は、クライアントの位置も止まります。信号が途切れた場合に走り続けるか止めるかは、利用するアプリが決めます。既定では上限なしで走り続けます。止める場合は次のように上限を設定します。`TimelineStatus.SecondsSinceHost`で最後に状態を受けてからの秒も読めます。

```csharp
var options = new TimelineClientOptions { FreewheelLimit = TimeSpan.FromSeconds(5) };
using var timeline = TimelineClient.Connect(clock, new IPEndPoint(hostIp, 45881), options);
```

ホストが再起動すると時計のセッションが変わり、クライアントは`Acquiring`に戻って、新しい状態が届くまで位置を出しません。

Timeline層は位置を配る仕組みで、別PC間で同じフレームを表示する精度は測定していません。ループバックのテストは同一PCでの結果です。

## ホストの冗長化: 2台のホストで備える

ClockとTimelineのホストを2台用意して、互いの予備にできます。片方のホストが止まると、もう一方が同じセッションIDのまま時刻と再生位置を配り続け、クライアントはそちらへ移ります。同じセッションIDのまま移るので、時刻の読みは段差なく続き、Timelineの位置も飛びません。ホスト1台の構成は今までと同じ書き方・同じパケットで動きます。

この仕組みはHeartbeat層を使いません。2台のホストはClockの問い合わせで互いを見ています。Heartbeat層は、再生機（主と予備）の停止を検知して、出力を切り替える合図に使うためのものです。

- 2台のホストは互いを相手（`HostOptions.Peer`）にし、1台だけを「副」（`Secondary = true`）にします。片方だけに相手を設定した構成は対象外です。
- 一方が`Reference`（時刻の基準）、もう一方が`Following`（相手に同期して同じ時刻を配る）になります。`Following`のホストは、相手の応答が既定で1秒途絶えると`Reference`に昇格します。
- 2台とも`Reference`になったとき（下の限界を参照）は、「副」が譲ります。ただしセッションIDが違い、時刻の差が1秒以上あるときは、あとから始まった系列が譲ります。「副」の設定が2台で同じなら`PeerConflict`イベントで知らせ、自動では解消しません。
- Timelineのホストは、土台のClockのホストが`Reference`の間だけ書き込めます。それ以外の間は相手の状態を写して配り、`Play`などの操作は`InvalidOperationException`になります。`Report`は何もしません。
- クライアントは候補を順序つきで受け取り、先頭の候補から始めます。現在のホストの応答が既定で1秒途絶えると、応答しているほかの候補へ移ります。止まったホストが復帰しても、自動では元のホストへ戻りません。本番中に2回目の切り替えが起きるのを避けるためです。復帰したホストは`Following`として予備に回ります。

詳しい規則と既定値は[通信仕様のホストの冗長化](docs/protocol.md#ホストの冗長化)と[タイムライン通信仕様のホストの冗長化](docs/timeline-protocol.md#ホストの冗長化)を参照してください。

### C#から使う

ホスト側（2台とも同じコードで、相手のアドレスと`Secondary`だけを変えます）:

```csharp
using System;
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

// こちらは192.0.2.10の「主」。192.0.2.11では peerIp を192.0.2.10にし、Secondary = true にする。
var peerIp = IPAddress.Parse("192.0.2.11");
using var clock = LiteClockSyncHost.Start(
    new IPEndPoint(IPAddress.Any, LiteClockSyncHost.DefaultPort),
    new HostOptions { Peer = new IPEndPoint(peerIp, LiteClockSyncHost.DefaultPort), Secondary = false });
using var timeline = TimelineHost.Start(
    clock, new IPEndPoint(IPAddress.Any, TimelineHost.DefaultPort),
    new IPEndPoint(peerIp, TimelineHost.DefaultPort), FrameRate.Fps30, startFrame: 108000);

// どちらも通信スレッドから呼ばれる。
clock.RoleChanged += (_, e) => Console.WriteLine($"role: {e.Previous} -> {e.Current}");
clock.PeerConflict += (_, _) => Console.WriteLine("both hosts have the same Secondary setting");
timeline.WritableChanged += (_, writable) => Console.WriteLine(writable ? "writable" : "read-only");

// Start はすぐに返る。役割が決まるまで（相手を探す間、既定で最大5秒）は応答しない。
await clock.WaitForReadyAsync();

// 書き込めるのは、このホストのClockが Reference の間だけ。
if (timeline.IsWritable) timeline.Play();
```

クライアント側:

```csharp
using System;
using System.Linq;
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

var hostIps = new[] { IPAddress.Parse("192.0.2.10"), IPAddress.Parse("192.0.2.11") };
using var clock = LiteClockSyncClient.Connect(
    hostIps.Select(ip => new IPEndPoint(ip, LiteClockSyncHost.DefaultPort)));
// Clockの候補と同じ数・同じ順で渡す。数が違えば ArgumentException。順序の違いは検出できない。
using var timeline = TimelineClient.Connect(
    clock, hostIps.Select(ip => new IPEndPoint(ip, TimelineHost.DefaultPort)));

// 通信スレッドから呼ばれる。SameSession なら時刻の読みは段差なく続いている。
clock.CurrentHostChanged += (_, e) =>
    Console.WriteLine($"host: {e.Previous} -> {e.Current} (same session: {e.SameSession})");

// 本番前に、予備のホストが応答しているかを確かめられる。
foreach (HostCandidateStatus host in clock.Hosts)
{
    Console.WriteLine($"{host.EndPoint} current={host.IsCurrent} responding={host.Responding} {host.Role}");
}
```

- 相手を設定したホストの`Start`はすぐに返ります。役割が決まるまでは`IsReady`がfalse、`SessionId`が0、`Role`が`Following`で、`Now`は`InvalidOperationException`を投げ、`TryRead`はfalseを返します。
- 写す状態をまだ受けていないTimelineのホストでは、`Position`・`CurrentFrame`・`Playing`・`FrameRate`が`InvalidOperationException`を投げ、`TryRead(out position)`はfalseを返します。
- 候補が1つのクライアントが送るパケットと送る間隔は、今までと同じです。違うのは、これまで通信スレッドを終わらせて`Completion`を失敗にしていたソケットのエラーでも止まらず、応答がなかったものとして動き続けることだけです。`FailoverAfter`と`StandbyPollInterval`の範囲は、候補が2つ以上のときだけ確かめます。

### 操作の出し先はアプリが決める

LCSは再生・停止などの操作を相手のホストへ転送しません。主のホストが止まったこと、予備が昇格したこと、書き込めるようになったことを、Clockの`RoleChanged`とTimelineの`WritableChanged`で知らせるだけです。アプリはこれらを受けて、操作の出し先を決めます（予備のホストの上で操作を続ける、別のPCの操作アプリへ知らせる、など）。

Timelineの操作（`Play`・`Stop`・`Locate`）は、Clockの`RoleChanged`ではなく、Timelineの`WritableChanged`か`IsWritable`を見て出してください。Timelineの書き込めるかどうかは、Clockの役割の変化から通常10msほど遅れて変わります。そのため、`RoleChanged`の処理の中で`Play()`を呼ぶと、まだ書き込めず`InvalidOperationException`になることがあります。また、役割が変わる瞬間に行った書き込みは、相手の状態が優先されて捨てられることがあります。

再生機の出力をスイッチャー（ATEM、vMix、OSCで操作する機器など）で切り替える場合も、LCSは検知して知らせるだけです。スイッチャーへの送信はこのリポジトリには含まず、別のリポジトリのアダプタで行います。

### デモ

タイムコードのデモで2台構成を試せます。2台のホストはそれぞれ相手のIPを指定し、1台を`primary`、もう1台を`secondary`にします。

```powershell
# 192.0.2.10 で
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- host 0.0.0.0 01:00:00:00 30 192.0.2.11 primary
# 192.0.2.11 で
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- host 0.0.0.0 01:00:00:00 30 192.0.2.10 secondary
# クライアントで
dotnet run --project samples/LiteClockSync.Timecode -c Release --no-build -- client 192.0.2.10 192.0.2.11
```

- ホストは行の末尾に役割（役割が決まる前は`Probing`）と、操作できるか（`writable`・`read-only`）を表示します。役割が変わると1行で知らせます。操作できるのは`Reference`のホストだけで、もう一方でキーを押すと、操作できないことを1行で知らせます。
- クライアントは行の末尾に、現在のホストの番号（コマンドラインで指定した順で`host 1`・`host 2`）と、もう一方のホストが応答しているかを表示します。現在のホストが変わると1行で知らせます。
- 1台のPCで試すときは、2台のホストをループバックの別のアドレスで待ち受けさせます（`host 127.0.0.1 01:00:00:00 30 127.0.0.2 primary`と`host 127.0.0.2 01:00:00:00 30 127.0.0.1 secondary`、クライアントは`client 127.0.0.1 127.0.0.2`）。OSによっては、`127.0.0.1`以外のループバックのアドレスを使う前に設定が要ります。
- デモは状態を表示するだけで、何も切り替えません。

### ホストの冗長化の限界

- 2台のホストの間の回線だけが切れ、クライアントからは両方が見える場合、予備は昇格し、同じセッションIDの`Reference`が2台できます。互いが見えないので解消できません。時刻は2台の発振器の差で少しずつ離れ、Timelineの操作は、操作したホストにつながったクライアントにしか届きません。回線が戻ると「副」が`Following`に回り、「副」で行った操作は捨てられます。
- 2台の間のパケットが約1秒続けて失われると、予備は誤って昇格します。回線が戻れば自動で1台の`Reference`に戻りますが、その間は上と同じ状態になります。
- ホストが止まる直前のTimelineの変更が予備に届いていなければ、切り替え後は変更前の状態に戻ります。
- 予備のホストにつないだクライアントの時刻には、予備と主の同期の誤差が加わります。
- 0.2.0以前のクライアントは`Following`のホストと「副」のホストを使えません。「主」のホストが`Reference`の間は、今までどおり通信できます。
- 3台以上のホスト、ホストの自動発見、認証は対象外です。
- 切り替えのテストは同一PCのループバックでの結果です。別PC間では、プロセスを止める形で4回測っただけです（[検証内容](docs/validation.md)）。ケーブルを抜いた場合、切り替え後のクライアントどうしの時刻の一致、Unityでの動作は確かめていません。

## Heartbeat: 機器の停止を検知する

`LiteClockSync.Heartbeat` は、機器が動いているかをLAN内で知らせ合う層です。主と予備の再生機を用意したときに、どちらかが止まったことを数フレーム以内に検知するために使います。ClockにもTimelineにも依存しないので、単独でも使えます。ClockとTimelineのホストの冗長化は、Heartbeat層を使わずに動きます。

- 送り手（`HeartbeatSender`）は専用のスレッドから一定間隔（既定8ms）で40バイトのUDPパケットを宛先へ送ります。宛先は複数指定できます。既定ポートはUDP `45882`です。
- アプリは描画などの1周ごとに`Tick()`を呼び、パケットに載るカウンタ（counter）を進めます。`Tick()`は値を増やすだけで、送信も待ちもしません。`SetStatus(uint)`でアプリが自由に使う値を載せられます。
- 受け手（`HeartbeatMonitor`）は送信元のIPアドレスとchannelの組ごとに状態を判定し、変わると`PeerChanged`イベントを出します。

| 状態 | 意味 |
|---|---|
| `Alive` | パケットが届き、counterも進んでいる |
| `Stalled` | パケットは届いているが、counterが`StallAfter`を超えて進んでいない（描画ループだけが止まった場合など） |
| `Lost` | 最後のパケットから`LostAfter`を超えた。前もって登録しただけで、まだ1つも受けていない相手も含む |

既定のしきい値は`LostAfter`・`StallAfter`とも100ms（30fpsの3フレーム分）です。実際に使うしきい値は、設定した値と、相手がパケットで知らせてきた送信間隔の3倍の、長いほうです。送り手が起動し直すと、`Restarted`を付けた`PeerChanged`が出ます。

LCSは検知して知らせるだけで、切り替えはしません。切り替えるかどうかは、イベントを受けたアプリが決めます。スイッチャー（ATEM、vMix、OSCで操作する機器など）への送信は、このリポジトリには含まず、別のリポジトリのアダプタで行います。切り替えたあとは、相手が`Alive`に戻っても自動で戻さない運用を勧めます。本番中に2回目の切り替えが起きるのを避けるためです。

### デモ

監視する側（全IPv4インターフェースのUDP `45882`で待ち受けます）:

```powershell
dotnet run --project samples/LiteClockSync.Heartbeat -c Release --no-build -- watch
```

送る側（IPを監視する側のLAN内IPに変更）:

```powershell
dotnet run --project samples/LiteClockSync.Heartbeat -c Release --no-build -- send 192.0.2.20
```

同一PCなら`send 127.0.0.1`で試せます。

- `send <宛先[,宛先...]> [間隔ms=8] [fps=60] [channel=0]`: 送り手を起動し、指定したfpsで`Tick()`を呼びます。1秒に1行、送ったパケット数とcounterを表示します。`S`で`Tick()`の一時停止と再開を切り替え（監視する側は`Stalled`を表示します）、`Q`または`Ctrl+C`で終了します。
- `watch [待ち受けるIP=0.0.0.0] [lostMs=100] [stallMs=100] [登録するIP,...]`: 受け手を起動し、状態が変わるとすぐに1行、さらに1秒ごとに相手ごとの状態を表示します。`stallMs`に`0`を指定すると`Stalled`の判定を無効にします。起動から5秒たっても何も受けていないときは、宛先とファイアウォールを確かめるよう標準エラー出力に1回だけ表示します。`Ctrl+C`で終了します。
- `measure <宛先> [間隔ms=8] [秒=10]`: 送信の間隔とCPU使用率を測ります。宛先がループバックなら、自分で受けた間隔を表示します。
- 宛先と待ち受けるアドレスは`IP`または`IP:ポート`で指定します。監視する側のファイアウォールでは、UDP `45882`の受信を許可してください。
- デモは状態を表示するだけで、何も切り替えません。

### C#から使う

`src/LiteClockSync.Heartbeat/LiteClockSync.Heartbeat.csproj`を参照するか、後述の手順でローカルのNuGetパッケージを作成します。

送り手（再生機）:

```csharp
using System.Net;
using LiteClockSync.Heartbeat;

// 監視する相手と監視役の2か所へ、既定の8ms間隔で送る。
using var sender = HeartbeatSender.Start(new[]
{
    new IPEndPoint(IPAddress.Parse("192.0.2.20"), HeartbeatSender.DefaultPort),
    new IPEndPoint(IPAddress.Parse("192.0.2.30"), HeartbeatSender.DefaultPort),
});

// 描画ループの1周ごとに呼ぶ。
sender.Tick();
sender.SetStatus(1);   // 任意の値。受け手は PeerStatus.Status で読める
```

受け手（監視役）:

```csharp
using System;
using System.Net;
using LiteClockSync.Heartbeat;

using var monitor = HeartbeatMonitor.Start(new IPEndPoint(IPAddress.Any, HeartbeatSender.DefaultPort));

// 判定スレッドから呼ばれる。ハンドラーは短く済ませる。
monitor.PeerChanged += (_, e) =>
    Console.WriteLine($"{e.Peer.Address} ch{e.Peer.Channel}: {e.Previous} -> {e.Current}{(e.Restarted ? " (restarted)" : "")}");

// 監視したい相手を登録しておくと、最初のパケットが届くまで Lost として一覧に載る。
monitor.Expect(IPAddress.Parse("192.0.2.10"));
monitor.Expect(IPAddress.Parse("192.0.2.11"));

foreach (PeerStatus peer in monitor.Peers)
{
    Console.WriteLine($"{peer.Address} {peer.State} counter {peer.Counter} lost {peer.LostPackets}");
}
```

60fpsの現場では、しきい値を3フレーム分（50ms）にします。フレーム数は`frames`で変えられます。

```csharp
using var monitor = HeartbeatMonitor.Start(
    new IPEndPoint(IPAddress.Any, HeartbeatSender.DefaultPort),
    HeartbeatMonitorOptions.ForFrameRate(60));   // LostAfter・StallAfterとも50ms
```

`Tick()`を呼ばないアプリでは、`StallAfter`を`null`にして`Stalled`の判定を無効にします。送信間隔は`HeartbeatSenderOptions.Interval`（1ms〜1秒）、1台のPCで複数の送り手を動かすときは`HeartbeatSenderOptions.Channel`で区別します。

```csharp
var options = new HeartbeatMonitorOptions { LostAfter = TimeSpan.FromMilliseconds(100), StallAfter = null };
```

`PeerChanged`は判定スレッドから呼ばれます。Unityなどで画面を更新する場合は、メインスレッドへ渡してください。ハンドラーの例外は無視され、判定は続きます。終了時は`Dispose`し、必要なら`Completion`を待ちます。`Dispose`は判定スレッドの終わりを待たないので、`Dispose`の直後にイベントがいくつか届くことがあります。推奨値の表、負荷の見積もり、この開発PCでの実測は[Heartbeat通信仕様](docs/heartbeat-protocol.md)を参照してください。

### Heartbeatの限界

- 2台だけで互いを監視すると、「相手が止まった」と「自分の回線が切れた」を区別できません。スイッチャーを操作する第3のマシンでも受け手を動かし、主と予備の両方を見る構成を勧めます。
- 分かるのは、パケットが届いているかと、counterが進んでいるかだけです。正しい映像が出ているかは分かりません。
- しきい値を短くすると、OSの一時的な停止やガベージコレクションで誤検知しやすくなります。
- Wi-Fiでは誤検知が増えます。監視する機器は有線でつなぐことを勧めます。
- 認証はありません。信頼できるLANを対象とします。
- ループバックのテストは同一PCでの結果です。別PC間の検知時間はWi-Fiの送り手2台で1回測っただけです（[検証内容](docs/validation.md)）。

<a id="unity"></a>

## Unityへ導入

Unity 2022.3以降を想定し、API Compatibility Levelを.NET Standard 2.1にします。Package Managerの「Add package from disk」で`packages/com.liteclocksync.core/package.json`を選択してください。コアにUnity APIへの依存はありません。

「Add package from git URL」では次のURLでも導入できます。

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.core
```

Timeline層を使う場合は、コアのパッケージを先に入れてから、Timelineのパッケージを追加します。ディスクからは`packages/com.liteclocksync.timeline/package.json`を選択し、git URLでは次のURLを使います。Timeline層のUnity向けサンプルはまだありません。

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.timeline
```

Heartbeat層のパッケージはコアに依存しないので、単独で追加できます。ディスクからは`packages/com.liteclocksync.heartbeat/package.json`を選択し、git URLでは次のURLを使います。Heartbeat層のUnity向けサンプルはまだなく、Unityへの導入も確かめていません。

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.heartbeat
```

Package Managerから「共通時計」サンプルをインポートし、`SharedClockExample`をGameObjectに追加します。

1. ホストでは`Run As Host`を有効にします。
2. クライアントでは`Host Address`にホストのLAN内IPv4を指定します。
3. 同期時刻から回転の位相を計算します。各端末でフレームレートが違っても同じ時間軸を参照します。

通信はバックグラウンドの専用スレッドで行います。Unity APIはメインスレッドから呼び出します。サンプルはバックグラウンド実行を有効にするため、1つのコンポーネントで使ってください。Unity Editor / Mono / IL2CPPの実機動作確認は別途必要です。WebGLは対象外です。

時計の同期と、画面更新・音声デバイスの同期は別です。同じフレームで表示されることやサンプル単位の音声同期は保証しません。

## LANで測る

```powershell
dotnet run --project samples/LiteClockSync.Probe -c Release --no-build -- 192.168.1.10 120 > probe.jsonl
```

ホスト名も指定できます。JSON Linesで状態・採用RTT・モデル補正量を記録し、最後に初回同期時間、Holdover時間、採用RTTのp50/p95/p99などを出力します。終了コード0は一度以上同期、2は同期できず終了、1は実行エラーです。

終了コード0は、測定中に一度も同期が途切れなかったという意味ではありません。初回同期までの待ち時間も指定した実行時間に含まれます。

30分の測定をファイルに保存し、コンソールには5秒ごとの進捗だけを表示する場合:

```powershell
dotnet run --project samples/LiteClockSync.Probe -c Release --no-build -- 192.168.1.10 1800 45880 run-30min.jsonl
```

ログファイルは新規作成し、既存ファイルを上書きしません。2台のクライアントを同じホストへ接続すれば、同じ`SessionId`と共通の経過時間を参照できます。ログの`elapsedSeconds`は各クライアント起動からの時間、`hostSeconds`は共有の時間軸です。各行には、PC間でログを比べるために、時計を読んだ時点のOSのUTC時刻（`utcUnixSeconds`）とその読み取りにかかった時間（`utcReadSpanMs`）も記録します。OSの日付と時刻は参考情報で、同期計算には使用しません。

ホストを一定時間で自動終了させるには、例として`host 192.168.1.10 45880 7200`を指定します（2時間）。

有線、Wi-Fiの平常時、通常のアプリ負荷がある時、ホストの停止・再起動を比較します。Tailscaleアドレスを指定した場合はVPN経路を含む測定になります。LAN内IPでの測定とは分けて記録してください。

**このプローブ単独では、別PC間の真の同期誤差を測定できません。** 往路と復路の遅延が違うと推定に偏りが生じます。RTTが短いことや補正量が小さいことは精度の証明ではありません。真の誤差評価には独立した共通基準または外部計測が必要です。

## 対象範囲

初版は信頼できるLAN向けです。Timeline層とHeartbeat層を含め、認証・暗号化・ディスカバリー（ホストの自動発見）はありません。ホストの冗長化は2台までで、3台以上のホストの構成と、第3の調停役を使った判定はありません。Heartbeat層は機器の停止を検知して知らせるだけで、スイッチャーの切り替えはしません。インターネットへの公開や信頼できない参加者がいる環境は対象外です。

## 構成

- `packages/com.liteclocksync.core`: Unity UPMパッケージと共有C#ソース
- `src/LiteClockSync`: 同じソースを.NET Standard 2.1 DLLとしてビルド
- `packages/com.liteclocksync.timeline`: Timeline層のUnity UPMパッケージと共有C#ソース
- `src/LiteClockSync.Timeline`: Timeline層のソースを.NET Standard 2.1 DLLとしてビルド
- `packages/com.liteclocksync.heartbeat`: Heartbeat層のUnity UPMパッケージと共有C#ソース
- `src/LiteClockSync.Heartbeat`: Heartbeat層のソースを.NET Standard 2.1 DLLとしてビルド
- `samples/LiteClockSync.Console`: ホスト・クライアントのコンソールサンプル
- `samples/LiteClockSync.Timecode`: タイムコードを再生・表示するTimeline層のデモ
- `samples/LiteClockSync.Heartbeat`: Heartbeat層の送り手・受け手・測定のデモ
- `samples/LiteClockSync.Probe`: 実機用のJSONL測定コマンド
- `tests/LiteClockSync.Tests`: 外部テストパッケージ不要の検証プログラム
- [通信仕様](docs/protocol.md)
- [タイムライン通信仕様](docs/timeline-protocol.md)
- [Heartbeat通信仕様](docs/heartbeat-protocol.md)
- [検証記録](docs/validation.md)
- [Wi-Fi実機試験](docs/wifi-30min-results.md)
- [開発への参加](CONTRIBUTING.md)
- [変更履歴](CHANGELOG.md)

テストは実行プログラム形式で、`dotnet test`ではなく上記の`dotnet run --project tests/LiteClockSync.Tests`で実行します。ローカルのNuGetパッケージは`dotnet pack src/LiteClockSync -c Release -o artifacts/packages`、`dotnet pack src/LiteClockSync.Timeline -c Release -o artifacts/packages`、`dotnet pack src/LiteClockSync.Heartbeat -c Release -o artifacts/packages`で作成できます。NuGet.orgへの公開は行っていません。

CIではWindows・macOS・Linuxでビルド、テスト、パッケージ作成を行います。ループバックでのCI実行は、実ネットワークやUnity実機の検証を代替するものではありません。

## 参考

- [Meta SPTP](https://github.com/meta/time/blob/main/ptp/sptp/README.md)
- [NTP: PTPと4タイムスタンプ](https://www.ntp.org/reflib/ptp/)
- [Unityの.NET API対応](https://docs.unity3d.com/6000.0/Documentation/Manual/dotnet-profile-support.html)
