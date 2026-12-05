# Lite Clock Sync Timeline

Lite Clock Syncの共通時計の上で、再生位置（タイムライン）とタイムコードをLAN内で共有する純C#ライブラリです。現在は試作段階です。

- `com.liteclocksync.core` に依存します。.NET Standard 2.1に対応し、外部の実行時ライブラリには依存しません。
- このバージョンには、フレームレート（`FrameRate`）とタイムコードの変換（`Timecode`）が含まれます。
- 同期精度は保証しません。

詳細は[リポジトリのREADME](https://github.com/faio1230/LiteClockSync#readme)を参照してください。

MITライセンスで提供します。
