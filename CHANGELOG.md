# 変更履歴

## 0.3.0 — 未リリース

- 機器が動いているかを知らせ合うHeartbeat層`LiteClockSync.Heartbeat`を追加（UPMパッケージ`com.liteclocksync.heartbeat`、.NET Standard 2.1プロジェクト`src/LiteClockSync.Heartbeat`）。ClockにもTimelineにも依存しません。Heartbeat層の追加では、コアとTimeline層のコードと通信形式は変更していません（コアとTimeline層の変更は、下のホストの冗長化の項目にまとめています）。
- `HeartbeatSender`を追加。専用のスレッドから一定間隔（既定8ms、1ms〜1秒）で全宛先へ送ります。宛先ごとに接続済みのソケットを持ち、パケットごとにメモリを確保しません。接続や送信に失敗した宛先は1秒に1回まで接続し直し、ほかの宛先へは送り続けます。`Tick()`でcounterを進め、`SetStatus(uint)`で任意の値を載せられます。
- `HeartbeatMonitor`を追加。送信元のIPアドレスとchannelの組ごとに`Alive`・`Stalled`・`Lost`を2msごとに判定し、変わると`PeerChanged`を出します。送り手の起動し直しには`Restarted`を付けます。既定のしきい値は`LostAfter`・`StallAfter`とも100msで、実際には相手の送信間隔の3倍との長いほうを使います。`Expect`による相手の登録、`Peers`による相手ごとの状態の読み出し、`HeartbeatMonitorOptions.ForFrameRate`に対応。受信は1つの`SocketAsyncEventArgs`を使い回します。送信元が1つのあいだはパケットごとにメモリを確保しません。前のパケットと違う送信元から届いたときは1パケットあたり約72バイトを確保します（.NET 8で測定。UnityのMono・IL2CPPでは送信・受信とも測っていません）。
- Heartbeatの通信仕様（40バイト固定、先頭`LCSH`、バージョン1、既定ポート45882）、推奨値、負荷の見積もり、この開発PCでの実測、限界を[docs/heartbeat-protocol.md](docs/heartbeat-protocol.md)に記載。
- 送り手・受け手・送信間隔の測定のコンソールデモ`samples/LiteClockSync.Heartbeat`を追加。デモは状態を表示するだけで、何も切り替えません。
- Heartbeat層のテスト16項目を追加（合計40項目）。ループバックでの結果は同一PCのもので、別PC間・実機での検知時間は測定していません。
- READMEに、Clock・Timeline・Heartbeatの3層の構成を追加し、層の名前の表記を英語にそろえました。
- CIのパッケージ作成にHeartbeat層を追加。
- Clockのホストの冗長化をコアに追加。2台のホストを互いの相手（`HostOptions.Peer`）にすると、一方が`Reference`（時刻の基準）、もう一方が`Following`（相手に同期して同じセッションIDで配る）になり、`Following`のホストは相手の応答が`PromoteAfter`（既定1秒）途絶えると、セッションIDと時刻を保ったまま`Reference`に昇格します。2台とも`Reference`になったときは、セッションIDが違い時刻の差が1秒以上ならあとから始まった系列が、それ以外は「副」（`HostOptions.Secondary`）が譲ります。「副」の設定が2台で同じなら`PeerConflict`を出します。同じセッションIDの中では、役割が変わっても時刻を戻さず、最大1%の速度差で寄せます。この仕組みはHeartbeat層を使いません。
- `HostRole`、`HostOptions`（`Peer`、`Secondary`、`ProbeTime` 既定3秒、`PromoteAfter` 既定1秒、`PollInterval` 既定250ms）、`HostRoleChangedEventArgs`を追加。`LiteClockSyncHost`に`Start(endpoint, options)`、`Role`、`IsReady`、`WaitForReadyAsync`、`TryRead(out seconds, out sessionId, out role)`、`Peer`、`Secondary`、`RoleChanged`、`PeerConflict`を追加。`Start(endpoint, options)`はすぐに返り、役割が決まるまでは`IsReady`がfalse、`SessionId`が0、`Role`が`Following`で、`Now`は`InvalidOperationException`を投げ、`TryRead`はfalseを返し、要求にも応答しません。`Peer`なしの`Secondary = true`は`ArgumentException`です。
- LCSPの6バイト目を応答のflagsにしました（bit 0: `Following`、bit 1: 「副」。要求では0）。versionは1のまま、48バイト固定です。相手を設定しないホストの応答は0.2.0と1バイトも変わりません。0.2.0以前のクライアントは`Following`のホストと「副」のホストの応答を不正な形式として捨てるので、それらのホストを使えません。
- `LiteClockSyncClient.Connect(IEnumerable<IPEndPoint> hosts, options)`を追加。先頭の候補から始め、現在のホストの応答が`FailoverAfter`（既定1秒）途絶えると、直近`FailoverAfter`の半分以内に応答した候補へ移ります（セッションIDが同じ候補を優先）。同じセッションIDなら時刻の読みを段差なしで続けます。現在のホストの応答が`FailoverAfter`の半分を超えて途絶えている間は、ほかの候補へも`PollInterval`ごとに問い合わせます。元のホストが復帰しても自動では戻りません。`ClientOptions.FailoverAfter`、`ClientOptions.StandbyPollInterval`（既定1秒）、`CurrentHost`、`CurrentHostIndex`、`Hosts`（`HostCandidateStatus`）、`CurrentHostChanged`（`CurrentHostChangedEventArgs`）を追加。新しい設定の範囲は候補が2つ以上のときだけ確かめます。
- 候補が1つの`LiteClockSyncClient`も、これまで通信スレッドを終わらせて`Completion`を失敗にしていたソケットのエラーで止まらず、応答がなかったものとして動き続けるようにしました。
- Timelineのホストの冗長化を追加。`TimelineHost.Start(clock, endpoint, peer, rate, startFrame)`で相手のTimelineのホストと組むと、Clockが`Reference`の間だけ書き込め、それ以外の間は相手の状態をinstanceと改訂番号ごと写して配ります。昇格では改訂番号を1,000,000進めます。2台とも書き込める間は、自分の問い合わせ（250msごと）への応答でだけ改訂番号で追い越すので、追い越しは1台あたり毎秒4回ほどまでです。Clockの層が`Reference`を1台に戻すと、改訂番号を戻さずに1台の状態にそろえます。「副」の設定が2台で同じ（`PeerConflict`）間は2台とも`Reference`のままなので、そろわずに追い越し合いが続きます。`PeerConflict`は直すべき設定の誤りとして扱ってください。`IsWritable`、`WritableChanged`、`TryRead(out position)`を追加。書き込めない間の`Play`・`Stop`・`Locate`・`SetFrameRate`は`InvalidOperationException`を投げ、`Report`は何もしません。写す状態がない間は問い合わせに応答せず、`Position`・`CurrentFrame`・`Playing`・`FrameRate`は`InvalidOperationException`を投げます。Clockのセッションが変わってから状態が追いつくまでの間（10msほど）も、`Position`・`CurrentFrame`は`InvalidOperationException`を投げ、`TryRead(out position)`はfalseを返します。相手と組んだホストの`ClientCount`には相手のTimelineのホストも数えます。Clockのホストの相手の有無とTimelineのホストの相手の有無が合わないときは`ArgumentException`です。
- `TimelineClient.Connect(clock, IEnumerable<IPEndPoint> hosts, options)`を追加。時計のクライアントと同じ数・同じ順序の候補を渡し、時計のクライアントの現在のホストと対になる候補の状態だけを採用します。1つのホストを渡す`TimelineClient.Connect(clock, host, options)`は、時計のクライアントの候補が1つでなければ`ArgumentException`です。Timelineの通信形式とクライアントの採用規則は変えていません。instanceの意味は「Timelineの系列」に広がりました。
- ホストの冗長化の役割、規則、既定値、限界を[docs/protocol.md](docs/protocol.md)と[docs/timeline-protocol.md](docs/timeline-protocol.md)に記載。通信仕様の「範囲と拡張」を、2台までのホストの冗長化を含む書き方に改めました。
- タイムコードのデモ`samples/LiteClockSync.Timecode`で、ホストに相手のアドレスと`primary`・`secondary`を、クライアントに2つ目のホストを指定できるようにしました。ホストは役割と書き込めるかどうか、クライアントは現在のホストともう一方のホストが応答しているかを表示します。
- ホストの冗長化のテスト35項目を追加（合計75項目）。ループバックでの結果は同一PCのもので、別PC間の切り替えは確かめていません。
- READMEで、Clockを本体、TimelineとHeartbeatを必要なときに足す機能として説明し直し、2台構成の使い方と限界を追加しました。
- 別PC間で測ったホストの切り替えとHeartbeatの検知時間を[docs/validation.md](docs/validation.md)に追加。プロセスを止める形で1回ずつ測った値で、性能の仕様ではありません。
- タイムコードのデモの起動時の表示を、`primary`・`secondary`がこのホストの設定だと分かる文に直しました。
- コアとTimeline層のバージョンを0.3.0に更新（Timeline層が依存するコアも0.3.0）。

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
