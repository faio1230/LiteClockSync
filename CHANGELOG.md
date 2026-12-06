# 変更履歴

## 0.3.0 — 未リリース

- 機器が動いているかを知らせ合うHeartbeat層`LiteClockSync.Heartbeat`を追加（UPMパッケージ`com.liteclocksync.heartbeat`、.NET Standard 2.1プロジェクト`src/LiteClockSync.Heartbeat`）。ClockにもTimelineにも依存せず、コアとTimeline層のコードと通信形式は変更していません。
- `HeartbeatSender`を追加。専用のスレッドから一定間隔（既定8ms、1ms〜1秒）で全宛先へ送ります。宛先ごとに接続済みのソケットを持ち、パケットごとにメモリを確保しません。接続や送信に失敗した宛先は1秒に1回まで接続し直し、ほかの宛先へは送り続けます。`Tick()`でcounterを進め、`SetStatus(uint)`で任意の値を載せられます。
- `HeartbeatMonitor`を追加。送信元のIPアドレスとchannelの組ごとに`Alive`・`Stalled`・`Lost`を2msごとに判定し、変わると`PeerChanged`を出します。送り手の起動し直しには`Restarted`を付けます。既定のしきい値は`LostAfter`・`StallAfter`とも100msで、実際には相手の送信間隔の3倍との長いほうを使います。`Expect`による相手の登録、`Peers`による相手ごとの状態の読み出し、`HeartbeatMonitorOptions.ForFrameRate`に対応。受信は1つの`SocketAsyncEventArgs`を使い回します。送信元が1つのあいだはパケットごとにメモリを確保しません。前のパケットと違う送信元から届いたときは1パケットあたり約72バイトを確保します（.NET 8で測定。UnityのMono・IL2CPPでは送信・受信とも測っていません）。
- Heartbeatの通信仕様（40バイト固定、先頭`LCSH`、バージョン1、既定ポート45882）、推奨値、負荷の見積もり、この開発PCでの実測、限界を[docs/heartbeat-protocol.md](docs/heartbeat-protocol.md)に記載。
- 送り手・受け手・送信間隔の測定のコンソールデモ`samples/LiteClockSync.Heartbeat`を追加。デモは状態を表示するだけで、何も切り替えません。
- Heartbeat層のテスト16項目を追加（合計40項目）。ループバックでの結果は同一PCのもので、別PC間・実機での検知時間は測定していません。
- READMEに、Clock・Timeline・Heartbeatの3層の構成を追加し、層の名前の表記を英語にそろえました。
- CIのパッケージ作成にHeartbeat層を追加。

## 0.2.0 — タイムライン層

- 共通時計の上で再生位置を配るタイムライン層`LiteClockSync.Timeline`を追加（UPMパッケージ`com.liteclocksync.timeline`、.NET Standard 2.1プロジェクト`src/LiteClockSync.Timeline`）。コアの公開APIだけを使い、コアのコードと通信形式は変更していません。
- `FrameRate`（24・25・30・60・29.97ドロップフレームの定数と任意の分数）と、フレーム番号と`HH:MM:SS:FF`を変換する`Timecode`を追加。
- `TimelineHost`を追加。再生・停止・位置指定・フレームレート変更と、外部の再生系の位置を許容幅つきで受け取る`Report`に対応。状態が変わると、直近3秒以内に問い合わせてきたクライアント（最大256件）へ0・10・30msの3回知らせます。
- `TimelineClient`を追加。問い合わせと即時通知で状態を受け取り、改訂番号・時計セッション・インスタンスによる採用規則で古い状態を捨てます。`Acquiring`・`Locked`・`Freewheel`・`NoSignal`・`Closed`の状態、`FreewheelLimit`、`TimelineChanged`・`StateChanged`イベントを公開。
- 位置`TimelinePosition`に、フレームの中の端数を含む位置`ExactFrame`を追加。ホストの位置を1回で読む`TimelineHost.Position`を追加。
- タイムラインの通信仕様（64バイト固定、先頭`LCST`、バージョン1、既定ポート45881）を[docs/timeline-protocol.md](docs/timeline-protocol.md)に記載。
- 疑似的なタイムコードを再生するホストと、同じタイムコードを表示するクライアントのコンソールデモ`samples/LiteClockSync.Timecode`を追加。
- タイムライン層のテスト13項目を追加（合計24項目）。ループバックでの結果は同一PCのもので、別PC間の同期精度は測定していません。
- コアのパッケージのバージョンを0.2.0に更新。CIのパッケージ作成にタイムライン層を追加。

## 0.1.0 — 試作版の初期実装

- 純C# / .NET Standard 2.1で、ホストを基準とする共通時計のライブラリを追加。
- バージョン付き・固定長のUDP要求／応答プロトコルを定義。
- 時計のずれと周波数差の推定、遅延の大きい測定の除外、補正量に上限を設けた位相補正を実装。
- 初期取得中・同期済み・Holdover・停止済みの状態と、ホストセッションの情報を公開。
- ホスト／クライアントのコンソールサンプル、JSONL形式の測定ツール、Unity UPMサンプルを追加。
- 再現可能な時刻計算テストと、UDPループバックでの通信・起動・停止・復旧のテストを追加。
- Wi-Fiクライアント2台を使った試験結果を匿名化し、測定上の限界とともに記録。
- 名称をLight PTPからLite Clock Sync（LCS）へ変更。名前空間・クラス名・パッケージIDを改め、パケット先頭の識別子を`LPTP`から`LCSP`へ変更したため、改名前のビルドとは通信できません。

このバージョンにはメディアの再生タイムラインの配信は含まれていません。
