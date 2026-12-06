# Lite Clock Sync Heartbeat

機器が動いているかをLAN内のUDPで知らせ合う純C#ライブラリです。Lite Clock SyncのHeartbeat層にあたります。現在は試作段階です。

- ClockにもTimelineにも依存しません。このパッケージだけで使えます。.NET Standard 2.1に対応し、外部の実行時ライブラリには依存しません。
- 一定間隔（既定8ms）で40バイトのパケットを送る `HeartbeatSender` と、相手ごとに `Alive`・`Stalled`・`Lost` を判定して `PeerChanged` イベントを出す `HeartbeatMonitor` が含まれます。
- 既定のUDPポートは45882です。認証はなく、信頼できるLAN向けです。
- 検知して知らせるだけで、切り替えはしません。スイッチャーへの送信は含みません。
- イベントは判定スレッドから呼ばれます。Unity APIはメインスレッドから呼び出してください。Unityへの導入はまだ確かめていません。

使い方と限界は[リポジトリのREADME](https://github.com/faio1230/LiteClockSync#readme)、通信形式と推奨値は[Heartbeat通信仕様](https://github.com/faio1230/LiteClockSync/blob/main/docs/heartbeat-protocol.md)を参照してください。

MITライセンスで提供します。
