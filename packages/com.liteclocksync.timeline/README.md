# Lite Clock Sync Timeline

Lite Clock Syncの共通時計の上で、再生位置（タイムライン）とタイムコードをLAN内で共有する純C#ライブラリです。現在は試作段階です。

- `com.liteclocksync.core` に依存します。コアのパッケージを先に入れてから追加してください。.NET Standard 2.1に対応し、外部の実行時ライブラリには依存しません。
- フレームレート（`FrameRate`）とタイムコードの変換（`Timecode`）、タイムラインを配る `TimelineHost`、受け取って位置を求める `TimelineClient` が含まれます。
- 時計とは別のUDPポート（既定45881）を使います。認証はなく、信頼できるLAN向けです。
- 時計のホストを2台で組む構成では、Timelineのホストも2台で組みます。時計が `Reference` のホストだけが書き込め、もう一方は相手の状態を写して配ります。操作の出し先は、アプリが `RoleChanged` と `WritableChanged` を受けて決めます。
- イベントは通信スレッドから呼ばれます。Unity APIはメインスレッドから呼び出してください。
- LTC/MTCとの変換は含みません。同期精度は保証しません。

使い方とクライアントの状態は[リポジトリのREADME](https://github.com/faio1230/LiteClockSync#readme)、通信形式は[タイムライン通信仕様](https://github.com/faio1230/LiteClockSync/blob/main/docs/timeline-protocol.md)を参照してください。

MITライセンスで提供します。
