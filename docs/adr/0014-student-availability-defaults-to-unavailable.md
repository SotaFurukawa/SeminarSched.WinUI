# 0014: 生徒の出欠は「未設定＝出席不可」をデフォルトにする

Status: Accepted

## Context

v1.11.1までの生徒の出欠（StudentAvailability）は、「出欠データが1件も無い生徒は、全てのコマで
出席可能」として扱っていた（`SqliteScheduleRunService.BuildProblemAsync`・
`SqliteScheduleEditorService.GetAvailableSlotCodesForDateAsync`・
`SqliteFixedLessonService.IsStudentAvailableAsync`のいずれも、`NOT EXISTS(...StudentAvailability
WHERE StudentId=...)`で全コマ候補へfallbackしていた）。これは、`CourseSurveyImportService`が
アンケートに回答した生徒にしか`LessonRequest`を作らず、作る際は必ず全開講日×全コマぶんの
`StudentAvailability`を一括挿入する（`InsertStudentAvailability`）という前提に基づく設計だった。

ところが、以降に追加された次の2つの機能により、この前提が崩れていた。

1. 「受講希望」タブからアンケートを経由せず直接`LessonRequest`を追加できる機能
   （checkpoint142、ImportPage「受講希望を追加」）。
2. 体験生を共通の基本情報に登録せず、このプロジェクトだけに追加する「体験生を追加」機能
   （v1.11.0）。

これらの経路で追加された生徒は、`LessonRequest`こそ存在するが`StudentAvailability`行が1件も
無い。その結果、意図せず「全コマ出席可能」として扱われてしまい、ユーザーからは次の2点が報告
された。

- 「出席・出勤不可日程の編集」でこの生徒の出欠を変更しても、未配置一覧にカードが出てこない
  （チェックを入れた特定のコマだけが「出席可能」になった時点で、`StudentAvailability`に
  1件でも行ができてしまい、`NOT EXISTS(...)`のfallbackが外れる。その結果、触っていない他の
  コマ――本来は「未回答＝出席可能」のままのはず――が「行が無い＝出席不可」の判定に切り替わって
  しまい、全体として配置できるコマが大きく減ってしまっていた）。
- そもそも、出欠を一度も設定していない生徒が「全コマ出席可能」として自動作成の候補に紛れ込む
  こと自体、実態と合わない（本当に出席できるかどうかをスタッフが確認していないため）。

## Decision

生徒側の「出欠データが1件も無ければ全コマ候補扱い」というfallbackを完全に撤廃し、該当コマに
`AvailabilityLevel>0`の明示的な行が無い限り出席不可として扱うよう統一した。変更箇所:

- `SqliteScheduleRunService.BuildProblemAsync`（自動作成の候補生成）
- `SqliteScheduleEditorService.GetAvailableSlotCodesForDateAsync`（手動編集の未配置一覧）
- `SqliteFixedLessonService.IsStudentAvailableAsync`（手動配置の検証）
- `SqliteAvailabilityMatrixService.GetCalendarAsync`（出欠編集カレンダーの表示既定値、生徒のみ
  1→0へ変更）

この変更により、「出席・出勤不可日程の編集」で特定のコマだけにチェックを入れれば、そのコマ
だけが正しく出席可能になり、他のコマは（触っていなければ）出席不可のままになる。sparse（一部
だけ設定）かdense（アンケート取込みのように全コマぶん設定済み）かに関わらず、常に「そのコマに
明示的な出席可能の行があるかどうか」だけで判定されるようになったため、今回の不具合の再発もない。

講師側（出勤可否）は対象外とした。ユーザーの要望は「出席」（生徒の出欠）に関するものであり、
「出勤」（講師の出欠）を指す言葉ではない。また、v1.9.2で講師側の判定を「プロジェクト単位」から
「講師単位」へ戻したばかりであり、同じ変更を講師側にも広げると「＋講師を表示」で明示的に表示した
講師の扱いと再び衝突する可能性があるため、今回は生徒側に限定した。

### 新規に追加した生徒への影響と警告

出欠データが無い生徒が既定で出席不可になったことで、「受講希望を追加」や「体験生を追加」で
新しく生徒を登録しただけでは、出欠を別途設定するまで時間割に一切配置されなくなった。これは
意図した変更だが、気付かないまま放置されるとスタッフが混乱するため、「受講希望」が初めてになる
生徒の受講希望を保存したタイミングで、「出欠がまだ設定されていません」という警告ダイアログを
表示するようにした（`ImportPage.SaveLessonRequestRow_Click`→`ShowNewStudentAvailabilityWarningIfDueAsync`）。

この警告は毎回出すと煩わしいため、「しばらく表示しない（1週間）」チェックボックスを付け、
チェックすると7日間は再表示しない（`ImportPageReminderState`テーブル、プロジェクトにつき1行の
単純なスヌーズ状態）。7日を過ぎると、次に初めての受講希望を保存したタイミングで再び表示される。

## Consequences

- 既存の、または今後取り込むプロジェクトで、出欠データが一度も設定されていない生徒がいる場合、
  アップデート後に自動作成・手動配置の対象から外れる（配置されていたものが急に未配置になる、
  というよりは、元々配置されるべきでなかったものが正しく配置されなくなる、という整理）。
  アンケートを正常に取り込んでいるプロジェクトでは、生徒は必ず全コマぶんの`StudentAvailability`
  を持つため、影響はない。
- 既存の多数のテストfixtureが「生徒の出欠データ無し＝全コマ出席可能」という旧仕様に暗黙に
  依存していたため、該当するfixtureすべてに明示的な`StudentAvailability`行を追加した
  （`SqliteScheduleEditorServiceTests`・`SqliteScheduleRunServiceTests`・
  `SqliteFixedLessonServiceTests`・`SqliteAvailabilityMatrixServiceTests`）。
