# Lite Clock Sync

[![ビルドとテスト](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml/badge.svg)](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml)

[English README](README.en.md) · [MITライセンス原文](LICENSE) · [ライセンス参考訳](docs/license-ja.md)

LAN内のホストを基準に、複数のアプリケーションが共通の時間軸を使うための軽量な時刻同期ライブラリ。試作版 v0.2.0。

純C# / .NET Standard 2.1。Windows・macOSのデスクトップアプリとUnityで共有する設計です。GPS、インターネット、専用NIC、OS時計の変更は必要ありません。時刻の交換にはNTPやPTPでも使われている4つのタイムスタンプによる往復測定を使います。

**試作段階です。** ホスト基準の共通時計と、その上で再生位置を配るタイムライン層（`LiteClockSync.Timeline`）を提供します。LTC／MTCを受け取って変換するアプリと組み合わせれば、LTC／MTCの再生位置をLAN内の機器へ配って同期再生する用途にも使えます。LTC同期より高精度であるという比較検証は行っていません。

## 主な機能

- 外部の実行時ライブラリに依存しない純C#のコア。
- 明示的に指定した1台のホストに、複数のクライアントがそれぞれ同期。
- 48バイトの要求と48バイトの応答によるUDP時刻交換。
- 時刻差・周波数差の推定、遅延の大きい測定の除外、段階的な位相補正。
- 同期状態の取得と、セッションIDによるホスト再起動の検出。
- タイムライン層（`LiteClockSync.Timeline`）: 共通時計の上で、再生中かどうか・位置・フレームレートを配り、各クライアントで同じタイムコードを求める。状態が変わるとホストからすぐに知らせる。
- コンソールサンプル、タイムコードのデモ、JSONL測定ツール、Unity UPMパッケージ。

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

## タイムラインを配る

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

ホストは時計（UDP `45880`）とタイムライン（UDP `45881`）を同時に起動し、停止中の状態でタイムコードを表示します。行の末尾には、直近3秒以内に問い合わせてきたクライアントの数を`clients 2`のように表示します。`Space`で再生と停止を切り替え、`R`で開始位置へ戻り、`Q`または`Ctrl+C`で終了します。クライアントはタイムコードと状態を表示し、`Ctrl+C`で終了します。起動から5秒たっても同期しないときは、ホストのIPとファイアウォールを確かめるよう標準エラー出力に1回だけ表示します。ホスト側のファイアウォールでは両方のポートの受信を許可してください。

- フレームレートは`24`、`25`、`30`、`60`、`29.97df`（29.97fpsドロップフレーム）から選びます。既定は`30`、開始位置の既定は`01:00:00:00`です。`29.97df`では、開始位置のフレームの前の区切りに`:`と`;`のどちらも使えます。
- キー操作にはネイティブのコンソールが必要です。入力をリダイレクトして起動すると、ホストはすぐに再生を始め、キーは読みません。
- 出力をリダイレクトすると、1秒に1行ずつ書き出します。
- デモは共通のタイムコードを表示するだけで、同期精度は測定しません。

### C#から使う

`src/LiteClockSync.Timeline/LiteClockSync.Timeline.csproj`を参照するか、後述の手順でローカルのNuGetパッケージを作成します。タイムライン層はコアの`LiteClockSyncHost`・`LiteClockSyncClient`と組み合わせて使います。

```csharp
using System.Net;
using LiteClockSync;
using LiteClockSync.Timeline;

// ホスト側。時計のホストとタイムラインのホストを起動する。停止中・01:00:00:00から始める。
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

終了時はタイムライン、時計の順に`Dispose`し、必要なら`Completion`を待ちます。タイムラインのホスト・クライアントは時計のホスト・クライアントを破棄しません。

`Report(playing, frame, hostSecondsAtFrameStart)`は、LTC／MTCなど外部の再生系から位置を受け取る変換アプリ向けのメソッドです。「共通時刻`hostSecondsAtFrameStart`に`frame`が始まった」という意味で、毎フレーム呼んでかまいません。再生中かどうかが同じで、ずれが許容幅（`ReportToleranceFrames`、既定0.5フレーム）以内なら何もせず、クライアントへも知らせません。再生・停止が変わったときと、許容幅を超えたときだけ新しい状態として配ります。`hostSecondsAtFrameStart`が負、NaN、無限大のときは`ArgumentOutOfRangeException`を投げます。変換アプリ自体はこのリポジトリには含みません。

`TimelineChanged`は新しい状態を採用したとき、`StateChanged`は下の状態が変わったときに発生します。どちらも通信スレッドから呼ばれます。Unityなどで画面を更新する場合は、メインスレッドへ渡してください。ハンドラーの例外は無視され、通信は続きます。`TimelineChanged`の`FrameDelta`は同じ時刻で比べた新旧の位置の差（フレーム数）です。小さな補正か大きな移動かは利用側で判断します。

### タイムラインの状態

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

タイムライン層は位置を配る仕組みで、別PC間で同じフレームを表示する精度は測定していません。ループバックのテストは同一PCでの結果です。

<a id="unity"></a>

## Unityへ導入

Unity 2022.3以降を想定し、API Compatibility Levelを.NET Standard 2.1にします。Package Managerの「Add package from disk」で`packages/com.liteclocksync.core/package.json`を選択してください。コアにUnity APIへの依存はありません。

「Add package from git URL」では次のURLでも導入できます。

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.core
```

タイムライン層を使う場合は、コアのパッケージを先に入れてから、タイムラインのパッケージを追加します。ディスクからは`packages/com.liteclocksync.timeline/package.json`を選択し、git URLでは次のURLを使います。タイムライン層のUnity向けサンプルはまだありません。

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.timeline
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

初版は信頼できるLAN向けです。タイムライン層を含め、認証・暗号化・自動ホスト選出・ディスカバリー・複数ホストの合議はありません。インターネットへの公開や信頼できない参加者がいる環境は対象外です。

## 構成

- `packages/com.liteclocksync.core`: Unity UPMパッケージと共有C#ソース
- `src/LiteClockSync`: 同じソースを.NET Standard 2.1 DLLとしてビルド
- `packages/com.liteclocksync.timeline`: タイムライン層のUnity UPMパッケージと共有C#ソース
- `src/LiteClockSync.Timeline`: タイムライン層のソースを.NET Standard 2.1 DLLとしてビルド
- `samples/LiteClockSync.Console`: ホスト・クライアントのコンソールサンプル
- `samples/LiteClockSync.Timecode`: タイムコードを再生・表示するタイムライン層のデモ
- `samples/LiteClockSync.Probe`: 実機用のJSONL測定コマンド
- `tests/LiteClockSync.Tests`: 外部テストパッケージ不要の検証プログラム
- [通信仕様](docs/protocol.md)
- [タイムライン通信仕様](docs/timeline-protocol.md)
- [検証記録](docs/validation.md)
- [Wi-Fi実機試験](docs/wifi-30min-results.md)
- [開発への参加](CONTRIBUTING.md)
- [変更履歴](CHANGELOG.md)

テストは実行プログラム形式で、`dotnet test`ではなく上記の`dotnet run --project tests/LiteClockSync.Tests`で実行します。ローカルのNuGetパッケージは`dotnet pack src/LiteClockSync -c Release -o artifacts/packages`と`dotnet pack src/LiteClockSync.Timeline -c Release -o artifacts/packages`で作成できます。NuGet.orgへの公開は行っていません。

CIではWindows・macOS・Linuxでビルド、テスト、パッケージ作成を行います。ループバックでのCI実行は、実ネットワークやUnity実機の検証を代替するものではありません。

## 参考

- [Meta SPTP](https://github.com/meta/time/blob/main/ptp/sptp/README.md)
- [NTP: PTPと4タイムスタンプ](https://www.ntp.org/reflib/ptp/)
- [Unityの.NET API対応](https://docs.unity3d.com/6000.0/Documentation/Manual/dotnet-profile-support.html)
