# ADR 0015: オンラインプロダクトキー認証（GAS + スプレッドシート台帳）

- Status: Accepted（v1.15.0でリリース。未決事項1・3は2026-12-10に解決。未決事項2は引き続き
  deferred、下記参照）
- Date: 2026-12-09

## 背景・ユーザーの要望

[ADR 0006](0006-product-key-licensing.md)のオフライン専用プロダクトキー検証（埋め込みHMAC秘密鍵、
年度ローテーション、サーバー無し）は、ADR 0006自身の「Deferred」節で次のように明記していた。

> 正式リリース後の強化（ユーザー自身の明言どおり、今は着手しない）: サーバーサイド検証
> （オンラインactivation）、キーごとの失効・再発行、校舎ごとの一意なキー発行・台帳管理、
> 難読化の強化（Secretのリポジトリ外部化など）。

ユーザーから、この3点（サーバーサイド検証・失効・台帳管理）を実装する次の要望を受けた（要約）。

> プロダクトキー認証を追加してほしい。サーバーはGoogle Apps Script（GAS）のウェブアプリ、台帳は
> Googleスプレッドシートを使う（無料運用のため）。アプリでキーを入力→GASへPOST→スプレッドシートで
> 判定・記録→結果をJSONで返す→アプリ内に表示、という流れで、ブラウザは開かずアプリ内で完結させる。
> キー形式はXXXXX-XXXXX-XXXXX-XXXXX（20文字）。未認証の状態で起動したら、時間割の画面より先に
> 認証画面を出す。認証後はネットが無くても起動できるようにし、保存ファイルを別のPCへコピーしても
> 通らないようにする。

この要望はADR 0006が自ら「今は着手しない」としていた項目を実装するものであり、設計の方向自体に
対する異論ではない（ADR 0006を書き換えるのではなく、新しいADRとしてここに記録する）。

## Decision

- **キー形式・認証機構はADR 0006と完全に別物にする。** `XXXX-XXXX-XXXX`（16進数、埋め込みHMAC）
  ではなく `XXXXX-XXXXX-XXXXX-XXXXX`（英数字20文字、`0`/`O`・`1`/`I`/`L`等を除いた31文字の
  アルファベット）とし、検証は常にGASへのオンライン問い合わせで行う。アプリとGASの間に共有秘密は
  置かない（ユーザーの割り切り「アプリに埋め込んでも取り出されるため不要」）。

- **サーバー: `tools/LicenseServer/Code.gs`（GoogleスプレッドシートにバインドしたApps Script）。**
  Keysシート（A=キー/B=状態/C=PC識別子/D=使用日時/E=メモ）と、全リクエストを記録するLogシートを
  持つ。`doPost`が`{key, machineId, appVersion}`を受け取り、`{status, message}`を返す。判定は
  未使用→ok（使用済みへ更新）、使用済み・同一PC→ok（再インストール許容）、使用済み・別PC→used、
  無効→revoked、台帳に無い→invalid、予期しない例外→error。`LockService`で判定〜記録をアトミックに
  行う。キー発行用のスプレッドシートカスタムメニュー（「ライセンス」→「キーを発行」）も同じ
  `Code.gs`に実装した。手順・運用方法は`tools/LicenseServer/README.md`。

- **アプリ側の層分け（既存のGitHubUpdateCheckService/IUpdateCheckServiceの境界と同じ切り方）:**
  - `SeminarSched.Domain.Licensing.OnlineLicenseKey`: キー文字列の正規化・表示整形だけを行う
    純粋関数（ネットワーク・ストレージ不使用）。
  - `SeminarSched.Domain.Licensing.MachineIdentifierHasher`: `MachineGuid`文字列＋アプリ固有文字列
    のSHA-256ハッシュ化だけを行う純粋関数。
  - `SeminarSched.Application.Licensing`: `ILicenseActivationService`（GASへの問い合わせ）、
    `ILicenseStateStore`・`LicenseState`（ローカル保存）、`IMachineIdentifierProvider`
    （PC識別子取得）の3つのインターフェースと、`LicenseActivationStatus`/`LicenseActivationResult`。
  - `SeminarSched.Infrastructure.Licensing`:
    `GasLicenseActivationService`（HttpClient、タイムアウト30秒。GASが返す302リダイレクトは
    HttpClientの既定の自動リダイレクト追従（POST→GET切り替え）にそのまま乗る。明示的なリダイレクト
    処理のコードは書いていない）、
    `LicenseActivationResponseParser`（レスポンスJSONの解釈だけを行う純粋関数。
    `GitHubReleaseParser`と同じ位置付け）、
    `RegistryMachineIdentifierProvider`（`HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid`を読み、
    `MachineIdentifierHasher`でハッシュ化。このレジストリキーはWOW64リフレクション対象外のため
    `RegistryView`の明示指定は不要）、
    `FileLicenseStateStore`（DPAPI暗号化＋ファイル保存。詳細は次項）、
    `LicenseStatePayloadSerializer`（`LicenseState`のJSON往復だけを行う純粋関数。DPAPI自体からは
    分離し、CIでDPAPIに触れずテストできるようにしている）。
  - `App.xaml.cs`に既存の静的サービスロケーターパターンで`App.LicenseActivation`・
    `App.MachineIdentifier`・`App.LicenseStateStore`を追加した（DIコンテナは導入していない）。

- **起動ゲート: `MainWindow.EnsureLicenseAuthorizedAsync`が新しい起動時チェックを担う。**
  `RootGrid_Loaded`からの呼び出しを、ADR 0006の`EnsureProductKeyAuthorizedAsync`からこちらへ
  **置き換えた**（ユーザー指示「未認証の状態で起動したら、時間割の画面より先に認証画面を出す」を、
  複数の認証ゲートが並行稼働する形ではなく単一のゲートとして解釈した）。保存済み`LicenseState`の
  `MachineIdHash`が今のPCのハッシュと一致すればオフラインのまま続行し、一致しなければ（未認証、
  または別PCの保存ファイルをコピーしてきた場合）`ContentDialog`でキー入力を要求する。認証中は
  `ProgressRing`を表示しボタン・入力欄を無効化し、結果は`InfoBar`（Severity=Success/Error）で
  表示する。`ok`以外はダイアログを閉じさせず再入力させ、「終了」ボタンでのみアプリを終了できる
  （認証なしでの利用を許可しない、ADR 0006と同じ方針）。

- **ADR 0006のコードは削除せず、起動ゲートから外しただけで残している。**
  `ProductKeyService`・`ProductKeyEntryControl`・`tools/SeminarSched.ProductKeyTool`、
  `MainWindow.EnsureProductKeyAuthorizedAsync`/`IsLicensed`/`ApplyLicenseLabel`、`SettingsPage`の
  既存の「ライセンス」見出し（`ReleaseLicense_Click`等）はすべてそのまま残っている（呼び出されない
  だけ）。`SettingsPage`には新しい「オンラインライセンス」見出しを別途末尾に追加した
  （既存行のGrid.Row再採番を避けるため、既存の「ライセンス」見出しの直後ではなく末尾に配置）。

- **ローカル保存の暗号化・PC識別子の一致確認（ユーザー要望を満たす部分）:**
  認証成功時、`LicenseState(NormalizedKey, MachineIdHash, ActivatedAtUtc)`を`FileLicenseStateStore`
  経由でDPAPI（`ProtectedData.Protect`、`DataProtectionScope.CurrentUser`）暗号化してから
  保存する。起動時は保存値の`MachineIdHash`が今のPCのハッシュと一致するかだけを見る
  （一致しなければ再認証を要求）。別PCへ保存ファイルをコピーした場合、DPAPIの復号自体が
  失敗する（`CurrentUser`スコープは同じユーザーアカウント・同じPCでなければ復号できない）ため、
  二重に「別PCでは通らない」が保証される。保存はJsonAppSettingsStoreと同じ「一時ファイル→
  `File.Move`」のアトミック書き込み。

## 未決事項（ユーザー確認待ち）

### 1. ADR 0006のオフラインスキームとの関係: 置き換えか並行稼働か（解決済み、2026-12-10）

ユーザーの要望文（「未認証の状態で起動したら、時間割の画面より先に認証画面を出す」）は単一の
認証画面を想定しているように読めること、そしてこの要望自体がADR 0006の「Deferred」項目
（サーバーサイド検証・失効・台帳管理）を実装するものであることから、**起動ゲートとしてはこちら
（ADR 0015のオンライン認証）だけを有効にし、ADR 0006のオフライン認証は呼び出さないようにした**。
ただしコードは削除していない。

v1.15.0リリース前にユーザーへ確認し、**「完全に置き換える」を明示指示された**（v1.7.1で実際に
配布した旧キーFD98-3C5A-E685を含め、ADR 0006のオフラインキーはこのリリース以降は機能しなくなる。
並行稼働（OR条件）は不採用）。

**追記（v1.17.4）:** 全クライアントの移行完了を受け、起動ゲートから外しただけで残していたADR 0006
側のコード自体も完全に削除した。詳細は[ADR 0006のAmendment（v1.17.4）](0006-product-key-licensing.md#amendmentv1174-オフライン専用スキームを完全廃止)参照。

### 2. ローカル保存先: `ApplicationData.LocalSettings`と`%LOCALAPPDATA%`の分岐を実装していない

ユーザー要望は「保存先は、アプリがパッケージ版（MSIX）か非パッケージ版かを確認して選ぶ
（`ApplicationData.LocalSettings`か`%LOCALAPPDATA%`）」だったが、**この分岐は実装せず、常に
`%LOCALAPPDATA%\SeminarSched.WinUI\license.dat`（ファイルベース）に統一した**。理由:

- 既存の同種の実装（`JsonAppSettingsStore`・`WorkspaceRootResolver`）を確認したところ、
  実際にはこのリポジトリはMSIXパッケージとして配布している（[ADR 0005](0005-windows-distribution.md)）
  にもかかわらず、両方とも常に`%LOCALAPPDATA%`のファイルへ無条件に保存しており、
  `Windows.Storage.ApplicationData`（WinRT）を使った実装はこのリポジトリに一件も存在しなかった。
  つまり「パッケージ版/非パッケージ版で保存先を分ける」という既存の前例自体が無かった
  （着手前に期待していた前例と異なっていたため、ここに明記する）。
- `SeminarSched.Infrastructure`は`net10.0`（WinRT投影を持たない素のTFM）をターゲットにしており、
  `Windows.ApplicationModel.Package.Current`や`Windows.Storage.ApplicationData`はWinUIプロジェクト
  側（`net10.0-windows10.0.26100.0`）でしか使えない。さらに`SeminarSched.WinUI.csproj`は
  `Microsoft.Windows.SDK.BuildTools.WinApp`を使っており、`dotnet run`での開発時実行でも
  デバッグ用パッケージID（AUMID）を自動登録する仕組みが既に入っているため、「`dotnet run`時は
  非パッケージ」という前提自体も単純ではない。
- 既存コードが一貫して「常にファイルベース、パッケージ有無を見ない」という単純化を選んでおり、
  v0.1.0から現在（v1.13.3）まで実運用で問題を起こしていない実績がある。

この単純化のまま進めるか、ユーザー要望どおり`ApplicationData.LocalSettings`分岐を別途実装するか
（その場合、WinUIプロジェクト側に`ILicenseStateStore`の追加実装を置く必要がある）はユーザー確認
待ち。

### 3. GASデプロイ後の実機確認（解決済み、2026-12-10）

ユーザーが`tools/LicenseServer/README.md`の手順（画像付きPDFガイドも別途作成済み）で実際に
スプレッドシート作成・`Code.gs`デプロイを行い、ウェブアプリURL
（`https://script.google.com/macros/s/AKfycbzc6ZjtBCQhnhFNEA1FvUUVQH6JZSxSooqX-iTtEEfr71-0Es2YemSltDgsBl8pOW4N/exec`）
を取得した。`GasLicenseActivationService.ActivationUrlPlaceholder`をこのURLへ差し替えたうえで、
存在しないテスト用キーを使った実際のPOSTで疎通確認を行い、`302`リダイレクト→
`content.googleusercontent.com`側の正しいJSON（`{"status":"invalid","message":"プロダクトキーが
正しくありません。"}`）が返ることを確認した。想定していた`doPost`の302リダイレクト→HttpClientの
自動GET追従の挙動は実際に意図通り動作する。

## 検証状況

- 新規追加した純粋ロジック（`OnlineLicenseKey`・`MachineIdentifierHasher`・
  `LicenseActivationResponseParser`・`LicenseStatePayloadSerializer`）はユニットテストで検証済み
  （`tests/SeminarSched.Domain.Tests/Licensing/`・`tests/SeminarSched.Infrastructure.Tests/Licensing/`）。
  レジストリ読み取り（`RegistryMachineIdentifierProvider`）・実際のDPAPI暗号化（
  `FileLicenseStateStore`）・実際のHTTP通信（`GasLicenseActivationService`）は、本リポジトリの
  既存の一貫した方針（`GitHubUpdateCheckService`・`GitHubUpdateInstaller`と同様、OSリソースや
  外部通信に直接触れるクラスは直接のユニットテストを設けない）に揃え、テスト対象外としている。
- `dotnet build`（Release/Debug、`-p:Platform=x64`）が0警告・0エラーで成功することを確認済み。
- 上記「未決事項3」のとおり、実際のGASデプロイへの疎通確認（テスト用キーでのPOST）を実施し、
  想定どおりのJSON応答を確認済み。
