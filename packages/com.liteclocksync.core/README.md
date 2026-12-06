# Lite Clock Sync

信頼できるLAN内で、ホストを基準とする共通時計を使うための純C#ライブラリです。現在は試作段階です。

- .NET Standard 2.1に対応し、外部の実行時ライブラリに依存しません。
- UDPによる時刻交換、時刻差・周波数差の推定、Holdover状態の取得に対応します。
- OSの時計は変更せず、GPSも必要ありません。
- IEEE 1588・Meta SPTP・NTPとの通信互換性はありません。
- 認証はありません。LTC/MTCの入出力はこのリポジトリの対象外です。同期精度は保証しません。

導入手順、サンプル、時計の意味、測定上の限界は[リポジトリのREADME](https://github.com/faio1230/LiteClockSync#readme)を参照してください。

MITライセンスで提供します。[ライセンスの日本語参考訳](https://github.com/faio1230/LiteClockSync/blob/main/docs/license-ja.md)も参照できます。
