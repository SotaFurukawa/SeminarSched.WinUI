# ADR 0006: プロダクトキーによるライセンス認証

- Status: Accepted for v0.15.0。v1.17.4でコード完全削除（Superseded, 2026-12-12）。
- Date: 2026-10-02

## 背景・ユーザーの要望

ユーザーから次の要望を受けた:

> プロダクトキーを実装したい。アプリの初回立ち上げ時にプロダクトキーを要求するようにする。
> このプロダクトキーは毎年2月1日に期限が切れるようにし、2/1以降にアプリが立ち上げられた時も
> 再度プロダクトキーを要求する。このプロダクトキーはひとまずオフライン向けとしておき、仮に
> 使い回されたとしても仕方ないものとする。正式リリースをしてからこの辺りをもう少し詰める。
> 仕様としては、入力されたプロダクトキーからハッシュ値のようなものを求め、それが現在の時刻
> から算出される年度とあっているかを調べる。(中略) また、永久的に使えるマスターキーを
> 用意しておく。これはハッシュ値が0になった場合には、再度2/1以降にプロダクトキーの入力を
> 要求しない。このプロダクトキーの入力によって、アプリ名のShikiwariの文字の横に○○年版と
> 記載されるようにする。マスターキーなら完全版と書いておく。

続けて、自動アップデート機能（GitHub Releases APIの無認証利用を検討）に関連して本リポジトリ
（`SeminarSched.WinUI`）をprivateからpublicへ切り替えるかという論点が生じた。ユーザーは
「プロダクトキーをわざわざ推測されるような技術もないと思うので、もうprivateからpublicに
切り替えていました」と回答し、検証ロジックのソースが公開されることを明示的に許容した。

## Decision

- **オフライン専用・低保証スキームとして意図的に設計する。** リポジトリがpublicである以上、
  検証アルゴリズムと埋め込み定数（`Secret`）はいずれソース閲覧で判明し得る。ユーザー自身が
  「使い回されても仕方ない」「正式リリース後に詰める」と明言しているため、現時点では
  リバースエンジニアリング耐性を目的とせず、**タイプミス・雑な改ざんの検出**と
  **年度ごとの自然なローテーション運用**を満たす最小限の設計にとどめる。
- **検証ロジック:** `src/SeminarSched.Domain/Licensing/ProductKeyService.cs`
  - キーは`XXXX-XXXX-XXXX`形式（4バイト値＋2バイトチェックサムの16進数、ハイフン区切り）。
  - 値は「年度（int）」または特別値`0`（マスターキー）。
  - 値バイトは固定マスク（`ObfuscationMask`）とのXORで難読化し、チェックサムは
    `HMACSHA256(Secret, 値バイト)`の先頭2バイト。改ざん・誤入力は高確率で検出できるが、
    `Secret`を知っていれば任意の値のキーを生成できる（意図どおり）。
  - 年度は`CurrentPeriodYear(now)`（`month >= 2 ? year : year - 1`）で判定し、2/1に自動的に
    ローテーションする。マスターキー（値`0`）は年度判定をスキップし常にvalid。
- **鍵生成は開発者自身がオフラインで行う。** `tools/SeminarSched.ProductKeyTool`
  （`SeminarSched.Domain`参照のコンソールアプリ）で
  `dotnet run --project tools/SeminarSched.ProductKeyTool -- 2027`のように年度またはmasterを
  渡して配布用キーを生成する。サーバーや外部APIは不要。
- **認証状態の永続化:** 既存のアプリ全体設定`AppSettings`
  （`%LOCALAPPDATA%\SeminarSched.WinUI\settings.json`、`JsonAppSettingsStore`）へ
  `ProductKeyIsMaster`（bool）・`ProductKeyYear`（int?）を追加する。プロジェクトファイル
  （`.jukuschedule`）ではなく機体単位の設定とした（プロジェクトを跨いで1本のライセンスで
  良いと判断したため）。
- **初回起動ゲート:** `MainWindow`のルート`Grid`の`Loaded`イベントで
  `IsLicensed(settings)`（マスター、または`ProductKeyYear == CurrentPeriodYear(now)`）を
  判定し、falseなら`ContentDialog`でプロダクトキー入力を要求する。無効なキーは
  `PrimaryButtonClick`内で`args.Cancel = true`として同じダイアログを閉じずに再入力させ、
  「終了」ボタンでアプリを終了する（認証なしでの利用は許可しない）。
  - **実装上の注意点（実機で発見）:** コンストラクタ直後や`Window.Activate()`直後の時点では
    まだ`XamlRoot`が存在せず、`ContentDialog.ShowAsync()`が例外を投げるが、
    fire-and-forgetで呼び出していたため例外が握りつぶされ、ダイアログが一切表示されない
    不具合が実機検証で判明した。ルート`Grid`の`Loaded`（実際にvisual treeへ接続された後）まで
    遅延させることで解決した。
- **表示:** `MainWindow`のWindow TitleとカスタムTitleBar、`AboutPage`のアプリ名見出しに
  `settings.ProductKeyLicenseLabel`（`"{year}年版"`または`"完全版"`、未認証はsuffixなし）を
  付記する。`SettingsPage`にも読み取り専用の「ライセンス」状態表示を追加した。

## 実機確認状況

- `dotnet run`起動で、未認証状態から (1) 初回起動時にダイアログが表示されること、
  (2) 不正なキー入力時にダイアログを閉じずにインライン赤字エラーが表示されること、
  (3) 正しい2026年キー入力でダイアログが閉じ、タイトルバー・設定・アプリ情報の3箇所すべてに
  「2026年版」が反映されること、(4) 設定ファイル（`settings.json`）へ
  `productKeyIsMaster: false, productKeyYear: 2026`が保存されること、(5) アプリを再起動しても
  同年度内であれば再度ダイアログが出ないこと、をすべて目視確認した。
- マスターキー（値`0`）の年度非依存の有効性は`ProductKeyServiceTests`の
  `Validate_MasterKey_IsAlwaysValidRegardlessOfDate`で検証済みだが、UIでの実機確認（マスター
  キー入力→「完全版」表示、終了ボタン押下でアプリが終了すること）は未実施。

## Deferred

- **正式リリース後の強化（ユーザー自身の明言どおり、今は着手しない）:** サーバーサイド検証
  （オンラインactivation）、キーごとの失効・再発行、校舎ごとの一意なキー発行・台帳管理、
  難読化の強化（`Secret`のリポジトリ外部化など）。
- マスターキー入力時の「完全版」表示・終了ボタンのUI実機確認。
- プロダクトキーを設定画面から後から変更・再入力する明示的なUI（現状は年度ロールオーバー時の
  自動再プロンプトのみ。必要になった時点で追加する）。

## Amendment（v1.7.1）: 同じ年度・masterで複数の異なるキーを発行できるようにする

ユーザー要望「このプロダクトキーはできればいくつも出せるような仕様にしてほしい」への対応。

- 既存設計は`値（年度 or 0）`から決定的にキーを計算するだけで、同じ値には常に同じキーしか
  生成できなかった（校舎ごとに別々のキーを配る、といったことができない）。
- 検証には関与しない2バイトの乱数「salt」を追加し、チェックサム（`HMACSHA256(Secret, 値バイト+
  saltバイト)`の先頭2バイト）の対象に含めた。`GenerateKey`はsaltを明示的に指定しない限り
  暗号学的乱数で毎回自動生成するため、`tools/SeminarSched.ProductKeyTool`を同じ引数で複数回
  実行するだけで、同じ年度・masterに対して無制限に異なる（しかしどれも正当に検証が通る）キーを
  発行できるようになった。
- **既に配布済みの旧形式キー（salt無し、16進12桁＝3グループ）は、そのまま引き続き有効。**
  `TryParseKey`が16進16桁（8バイト、salt付きの新形式）と16進12桁（6バイト、旧形式）の両方の
  長さを受け付け、それぞれ元の（旧形式はsalt無しの）アルゴリズムでチェックサムを検証するため、
  形式が混在しても破綻しない。本セッション中に実際に生成・配布した2026年版キー
  （`FD98-3C5A-E685`）が、この変更後も引き続き有効であることを回帰テストで固定している。
- キーごとの「どの校舎に配ったか」を追跡する台帳機能は、このAmendmentの対象外のまま
  （Deferredの「校舎ごとの一意なキー発行・台帳管理」は未着手）。saltは単に「複数の異なる文字列の
  有効なキーを発行できる」ことだけを満たす、最小限の変更。

## Amendment（v1.17.4）: オフライン専用スキームを完全廃止

本スキーム自体はv1.15.0でADR 0015のオンライン認証へ置き換え、起動ゲートから除外済みだったが、
コードは「ユーザー確認が取れるまで」残していた（[ADR 0015の未決事項1](0015-online-product-key-activation.md)参照）。

ユーザーから「全クライアントでオンラインライセンスに移行できたので、オフラインライセンスを
完全廃止したい」との明示指示を受け、起動ゲートから外していただけのコードを完全に削除した。

- 削除したもの: `src/SeminarSched.Domain/Licensing/ProductKeyService.cs`（検証・生成ロジック）、
  `tests/SeminarSched.Domain.Tests/Licensing/ProductKeyServiceTests.cs`、
  `tools/SeminarSched.ProductKeyTool`（鍵生成CLI、プロジェクト参照も`SeminarSched.WinUI.sln`から
  除去）、`MainWindow.EnsureProductKeyAuthorizedAsync`/`IsLicensed`/`ApplyLicenseLabel`
  （起動ゲートからは既に外れていた旧認証ダイアログ本体）、`AppSettings`の
  `ProductKeyIsMaster`/`ProductKeyYear`/`ProductKeyLicenseLabel`、`SettingsPage`の「ライセンス」
  見出し・「ライセンスを解除」ボタン・状態表示、`AboutPage`のアプリ名への年度/マスター付記。
- 残したもの: `ProductKeyEntryControl`（1文字ずつの入力枠UI自体はグループ数・文字種を汎用化した
  共有コンポーネントで、ADR 0015のオンラインキー入力が引き続き使用）。
- 既存の`settings.json`に`productKeyIsMaster`/`productKeyYear`が残っていても、
  `System.Text.Json`の既定動作により読み込み時に無視されるだけで、移行処理は不要。
- 本ADR・ADR 0015自体は（受理当時の設計判断の記録として）削除せず残す。
