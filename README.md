# Lite Clock Sync（仮称）

[![ビルドとテスト](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml/badge.svg)](https://github.com/faio1230/LiteClockSync/actions/workflows/ci.yml)

[English README](README.en.md) · [MITライセンス原文](LICENSE) · [ライセンス参考訳](docs/license-ja.md)

LAN内のホストを基準に、複数のアプリケーションが共通の時間軸を使うための軽量な時刻同期ライブラリ。初期実装 v0.1.0。

純C# / .NET Standard 2.1。Windows・macOSのデスクトップアプリとUnityで共有する設計です。GPS、インターネット、専用NIC、OS時計の変更は必要ありません。PTP・NTPの時刻交換の考え方を参考にした独自方式で、IEEE 1588・Meta SPTPとは通信互換性がありません。

**試作段階です。LTC／MTCの入出力と再生タイムラインの配信は未実装です。** 現在はホスト基準の共通時計を提供します。LTC同期より高精度であるという比較検証は行っていません。

## 主な機能

- 外部の実行時ライブラリに依存しない純C#のコア。Meta SPTPのラッパーではありません。
- 明示的に指定した1台のホストに、複数のクライアントがそれぞれ同期。
- 48バイトの要求と48バイトの応答によるUDP時刻交換。
- 時刻差・周波数差の推定、遅延の大きい測定の除外、段階的な位相補正。
- 同期状態の取得と、セッションIDによるホスト再起動の検出。
- コンソールサンプル、JSONL測定ツール、Unity UPMパッケージ。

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

<a id="unity"></a>

## Unityへ導入

Unity 2022.3以降を想定し、API Compatibility Levelを.NET Standard 2.1にします。Package Managerの「Add package from disk」で`packages/com.liteclocksync.core/package.json`を選択してください。コアにUnity APIへの依存はありません。

「Add package from git URL」では次のURLでも導入できます。

```text
https://github.com/faio1230/LiteClockSync.git?path=/packages/com.liteclocksync.core
```

Package Managerから「共通時計」サンプルをインポートし、`SharedClockExample`をGameObjectに追加します。

1. ホストでは`Run As Host`を有効にします。
2. クライアントでは`Host Address`にホストのLAN内IPv4を指定します。
3. 同期時刻から回転の位相を計算します。各端末でフレームレートが違っても同じ時間軸を参照します。

通信はバックグラウンドの専用スレッドで行います。Unity APIはメインスレッドから呼び出します。サンプルはバックグラウンド実行を有効にするため、1つのコンポーネントで使ってください。Unity Editor / Mono / IL2CPPの実機動作確認は別途必要です。WebGLは対象外です。

時計の同期と、画面更新・音声デバイスの同期は別です。同じフレームで表示されることやサンプル単位の音声同期は保証しません。

## LAN / Wi-Fiで測る

```powershell
dotnet run --project samples/LiteClockSync.Probe -c Release --no-build -- 192.168.1.10 120 > probe.jsonl
```

ホスト名も指定できます。JSON Linesで状態・採用RTT・モデル補正量を記録し、最後に初回同期時間、Holdover時間、採用RTTのp50/p95/p99などを出力します。終了コード0は一度以上同期、2は同期できず終了、1は実行エラーです。

終了コード0は、測定中に一度も同期が途切れなかったという意味ではありません。初回同期までの待ち時間も指定した実行時間に含まれます。

30分の測定をファイルに保存し、コンソールには5秒ごとの進捗だけを表示する場合:

```powershell
dotnet run --project samples/LiteClockSync.Probe -c Release --no-build -- 192.168.1.10 1800 45880 run-30min.jsonl
```

ログファイルは新規作成し、既存ファイルを上書きしません。2台のクライアントを同じホストへ接続すれば、同じ`SessionId`と共通の経過時間を参照できます。ログの`elapsedSeconds`は各クライアント起動からの時間、`hostSeconds`は共有の時間軸です。OSの日付はログ先頭の参考情報のみで、同期計算には使用しません。

ホストを一定時間で自動終了させるには、例として`host 192.168.1.10 45880 7200`を指定します（2時間）。

有線、Wi-Fiの平常時、通常のアプリ負荷がある時、ホストの停止・再起動を比較します。Tailscaleアドレスを指定した場合はVPN経路を含む測定になります。LAN内IPでの測定とは分けて記録してください。

**このプローブ単独では、別PC間の真の同期誤差を測定できません。** 往路と復路の遅延が違うと推定に偏りが生じます。RTTが短いことや補正量が小さいことは精度の証明ではありません。真の誤差評価には独立した共通基準または外部計測が必要です。

## 対象範囲

初版は信頼できるLAN向けです。認証・暗号化・自動ホスト選出・ディスカバリー・複数ホストの合議はありません。インターネットへの公開や信頼できない参加者がいる環境は対象外です。

UDPを採用し、同じ要求の再送はせず、次の測定を行います。QUICより常に高速・高精度という主張ではありません。QUIC DATAGRAMにも再送しない通信があり、暗号化・認証が必要なら検討対象になります。初版は外部ライブラリを増やさず、時刻交換を小さく保つためUDPを選んでいます。

## 構成

- `packages/com.liteclocksync.core`: Unity UPMパッケージと共有C#ソース
- `src/LiteClockSync`: 同じソースを.NET Standard 2.1 DLLとしてビルド
- `samples/LiteClockSync.Console`: ホスト・クライアントのコンソールサンプル
- `samples/LiteClockSync.Probe`: 実機用のJSONL測定コマンド
- `tests/LiteClockSync.Tests`: 外部テストパッケージ不要の検証プログラム
- [通信仕様](docs/protocol.md)
- [検証記録](docs/validation.md)
- [Wi-Fi実機試験](docs/wifi-30min-results.md)
- [開発への参加](CONTRIBUTING.md)
- [変更履歴](CHANGELOG.md)

テストは実行プログラム形式で、`dotnet test`ではなく上記の`dotnet run --project tests/LiteClockSync.Tests`で実行します。ローカルのNuGetパッケージは`dotnet pack src/LiteClockSync -c Release -o artifacts/packages`で作成できます。NuGet.orgへの公開は行っていません。

CIではWindows・macOS・Linuxでビルド、テスト、パッケージ作成を行います。ループバックでのCI実行は、実ネットワークやUnity実機の検証を代替するものではありません。

## 参考

- [Meta SPTP](https://github.com/meta/time/blob/main/ptp/sptp/README.md)
- [NTP: PTPと4タイムスタンプ](https://www.ntp.org/reflib/ptp/)
- [Unityの.NET API対応](https://docs.unity3d.com/6000.0/Documentation/Manual/dotnet-profile-support.html)
- [QUIC DATAGRAM — RFC 9221](https://www.rfc-editor.org/rfc/rfc9221.html)
