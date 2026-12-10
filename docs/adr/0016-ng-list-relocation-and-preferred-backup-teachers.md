# ADR 0016: NGリストの0.1移設 ＋ 通常授業担当設定への他優先講師（第一・第二候補）追加

- Status: Accepted（v1.16.0でリリース）
- Date: 2026-12-10

## 背景・ユーザーの要望

ユーザーからの要望（要約）:

> NGリストについては、通常授業担当設定と同じ場所で設定できるようにしたい。具体的には、現状0.4に
> 優先度があるが、ここに他優先講師を第一第二で追加できるようにし、その右にNG講師を追加する感じ
> です。今はアンケート取込で第一第二第三と入力させる形にしているが、これを基本情報に移す形です。

変更前の状態:

- 生徒×講師のNGリスト（科目を問わず全科目共通）は「0.6 生徒・講師NGリスト」という独立タブで
  管理していた。
- スケジューリング時の「正規の通常担当講師が都合悪い場合の代替候補」は、③アンケート取込画面
  （ImportPage）で学期ごとに毎回「第1希望・第2希望・第3希望講師」を手入力させる形
  （`LessonRequest.PreferredTeacher1/2/3Id`）になっていた。

この要望は3つの変更を含むが、ユーザーとの3ラウンドのすり合わせ（AskUserQuestion）＋実装中の
追加確認1回を経て、最終的な設計はユーザーの最初の提案（0.4へNGリストも統合する）とは異なる形に
なった。経緯を含めて以下に記録する。

## Decision

### 1. NGリストのUI配置は0.4ではなく0.1（生徒タブ）

ユーザーの最初の提案は「0.4（通常授業担当設定タブ）に他優先講師を追加し、その右にNG講師も追加する」
だったが、実装方針の確認で提示した2案（0.4内でNGリストを縦に積む／0.4内で左右に並べる）の
いずれも、ユーザーから明確に却下された。

> NG講師は０．４通常授業担当で修正せず、０．１で反映することとする。

NGリストのデータ構造（生徒単位、科目をまたいで全科目共通）は、0.4の行の単位（生徒×科目×講師）
と一致しないため、0.4の行へ物理的に統合するのではなく、既存のNGリストUI（検索・追加・一覧・
インライン編集）をそのまま**0.1（生徒タブ）内の別セクション**として移設した。「0.6 生徒・講師
NGリスト」の独立タブは廃止する。

### 2. 他優先講師（第一・第二候補）は既存の複数行機構の各行に追加する2カラム

[ADR 0009](0009-regular-lesson-profile-allows-duplicates.md)で対応した、v1.3.0時点の「同じ生徒・
同じ科目でも曜日により通常担当講師が複数人いる」仕組み（`RegularLessonProfile`が
(StudentId, SubjectId, RegularTeacherId)ごとに複数行持てる）は、ユーザー要望どおり**そのまま残す**。他優先講師（第一候補・第二候補）は、
この行を統合・置き換えるのではなく、各行に追加する2つの新しい任意カラム
（`PreferredBackupTeacher1Id`・`PreferredBackupTeacher2Id`、ともに`long?`、0以下はnullへ正規化）
として実装する。

### 3. 導出順序: 実在する追加の正規担当講師を他優先候補より先に埋める

スケジューラのハード制限（`SqliteScheduleRunService.RestrictPriorityFiveCandidatesToPreferredTeachers`
が優先度5の需要の代替講師を`PreferredTeacher1/2/3Id`＋正規担当講師に限定する）の正しさを優先し、
`CourseSurveyImportService.InsertLessonRequest`での`PreferredTeacher1/2/3Id`の導出は次の順で
枠（最大3枠）を埋める。

1. 同一(StudentId, SubjectId)の**他の実在する正規担当講師行**（複数行機構の2行目以降、トップ
   優先度行以外）を先に埋める。
2. 残り枠を、トップ優先度行の`PreferredBackupTeacher1Id`→`PreferredBackupTeacher2Id`で埋める。

実在する追加の正規担当講師（曜日違いで本当に教える可能性がある講師）を、単なる「代替候補」である
他優先候補より後回しにすると、優先度5の需要がスケジューラのハード制限により実在講師の枠を
確保できなくなる可能性があるため、この順序をADRとして明記する。

### 4. ③アンケート取込（ImportPage）の第1〜3希望手入力欄は廃止

`LessonRequest.PreferredTeacher1/2/3Id`自体は引き続き使われる（スケジューラ側の
`RestrictPriorityFiveCandidatesToPreferredTeachers`・`PreferencePenalty`は無改修）が、値は
上記の導出ロジックが自動的に設定する。ImportPage側の手入力ComboBox・手入力による上書き経路は
削除し、UIから該当欄自体を取り除いた。

### 5. スキーマ移行: 既存のALTER TABLE自己修復パターンを維持しつつ、Relax再構築SQLの見落としを回避

`SqliteProjectSchema.EnsureColumnsAsync`に`AddColumnIfMissingAsync`呼び出しを2つ追加し、既存の
他カラムと同じ自己修復パターン（`INTEGER NULL`、新規・既存プロジェクトファイル問わず一律に
ALTER TABLEで追加）に揃えた。

`EnsureCurrentAsync`の呼び出し順は`EnsureColumnsAsync`→`RelaxRegularLessonProfileUniqueConstraintAsync`
であり、後者は旧い狭いUNIQUE制約のプロジェクトファイルに対して「リネーム→新規作成→再INSERT→
旧テーブルDROP」を行う。この再構築SQLは当初カラム一覧をハードコードしたままだったため、新カラムを
`AddColumnIfMissingAsync`で先に追加しただけでは、「ALTER TABLEで列は追加されたが、まだRelaxの
再構築が走っていない」状態のプロジェクトファイルを開いた際に、既にその新カラムへ入っていたデータが
再構築後のテーブルから失われるリスクがあった。`RelaxRegularLessonProfileUniqueConstraintAsync`を
`pragma_table_info('RegularLessonProfile')`で既存カラムの有無を確認し、新カラムを含む／含まない
両方のプロジェクトファイルに対応できるよう修正した。この経路は
`tests/SeminarSched.Infrastructure.Tests/SqliteProjectSchemaTests.cs`の
`EnsureCurrentAsync_MigratesLegacyUniqueConstraint_PreservingPreferredBackupTeacherData`で回帰
テストとして固定している。

### 6. 共通名簿Excel往復: ヘッダー命名はヘッダー正規化の切り捨てルールを踏まえて決定

`SharedRosterImportService.CanonicalHeader`は、ヘッダー文字列の最初の全角「（」以降を丸ごと
切り捨てて正規化する。このため「他優先講師（第一候補）」「他優先講師（第二候補）」のように
区別点が最初の「（」の中にしかない命名は、正規化後に衝突してしまう。「第一候補他優先講師名から
選択」「第二候補他優先講師名から選択」のように、区別点を最初の「（」より前に置く命名にした
（自動解決IDカラムも同様に「第一候補他優先講師ID（自動・入力不要）」の形）。

## 検証状況

- `dotnet build SeminarSched.WinUI.sln -c Release -p:Platform=x64`が0警告・0エラーで成功。
- 新規追加5件を含む全366件のテストが通過（Domain 67・Application 21・Architecture 3・
  Optimization 76・Infrastructure 199）。
  - Domain: `RegularLessonProfile`の新フィールドの0以下→null正規化。
  - Infrastructure: `SqliteMasterDataRepository`の新2カラム往復、
    `SqliteProjectSchema`の上記5節のスキーマ移行回帰テスト、`SharedRosterWorkbookWriter`→
    `SharedRosterImportService`の実際のExcel書き出し→再取込往復テスト（ヘッダー衝突が無いことの
    実証）、`CourseSurveyImportService`の導出順序テスト（実在する追加正規担当講師が他優先候補より
    先に埋まることを確認）。
- 実機（dev-run）でのUI確認（0.1生徒タブのNGリストセクション、0.4の新ComboBox、ImportPageの
  欄削除後のレイアウト）は、この開発環境のスクリーンショット手段が意図しないセッションの画面を
  捉えてしまう既知の制約により、ADR 0015同様に今回も実施していない。
