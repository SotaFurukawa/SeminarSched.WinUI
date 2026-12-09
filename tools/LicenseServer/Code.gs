/**
 * SeminarSched.WinUI オンラインプロダクトキー認証サーバー（ADR 0015）
 *
 * GoogleスプレッドシートにバインドしたApps Scriptとして動かす。詳しい手順は同フォルダの
 * README.md を参照（スプレッドシートの作り方、ウェブアプリとしてのデプロイ設定、更新方法）。
 *
 * スプレッドシートの構成:
 *   - "Keys" シート: A=プロダクトキー / B=状態（未使用・使用済み・無効） / C=PC識別子 /
 *                     D=使用日時 / E=メモ（顧客名など）
 *   - "Log" シート:   A=日時 / B=キー / C=PC識別子 / D=結果 / E=アプリのバージョン
 *
 * アプリ側（C#）は { "key": "...", "machineId": "...", "appVersion": "..." } をPOSTし、
 * { "status": "ok"|"used"|"invalid"|"revoked"|"error", "message": "..." } を受け取る。
 * GASのウェブアプリはHTTPステータスを自由に返せないため、判定結果は常にこのstatusで表す。
 */

var KEYS_SHEET_NAME = 'Keys';
var LOG_SHEET_NAME = 'Log';

var KEY_STATUS_UNUSED = '未使用';
var KEY_STATUS_USED = '使用済み';
var KEY_STATUS_REVOKED = '無効';

// 0/O・1/I/L など紙やメールでの誤読・手入力ミスが起きやすい文字を除いた31文字。
var KEY_ALPHABET = '23456789ABCDEFGHJKMNPQRSTUVWXYZ';
var KEY_GROUP_COUNT = 4;
var KEY_GROUP_LENGTH = 5;

/**
 * アプリからのPOSTを受け取るエントリーポイント。
 * 受け取るJSON: { "key": "...", "machineId": "...", "appVersion": "..." }
 * 返すJSON:     { "status": "ok"|"used"|"invalid"|"revoked"|"error", "message": "..." }
 */
function doPost(e) {
  var normalizedKey = '';
  var machineId = '';
  var appVersion = '';
  var result;

  try {
    var body = JSON.parse(e.postData.contents);
    normalizedKey = normalizeKey_(body.key);
    machineId = (body.machineId || '').toString().trim();
    appVersion = (body.appVersion || '').toString().trim();

    // 同じキーが同時に送られても1台しか通らないよう、判定から記録までをLockServiceで排他制御する。
    // waitLockは既定で最大30秒待つ（GAS側のLockServiceの上限と同じ値にしてある）。
    var lock = LockService.getScriptLock();
    lock.waitLock(30 * 1000);
    try {
      result = judgeAndRecordKey_(normalizedKey, machineId);
    } finally {
      lock.releaseLock();
    }
  } catch (error) {
    // 想定外の例外（JSON解析失敗・スプレッドシートアクセス失敗等）は、すべてここでcatchして
    // status: "error" を返す。ここで例外を外へ投げるとGASが素のHTMLエラーページを返してしまい、
    // アプリ側のJSON解析が失敗するため、必ずこの関数内でJSONへ変換して返す。
    result = { status: 'error', message: '予期しないエラーが発生しました: ' + error };
  }

  try {
    appendLogRow_(normalizedKey, machineId, result.status, appVersion);
  } catch (logError) {
    // ログ書き込みの失敗自体は、認証結果そのものに影響させない（アプリへはresultをそのまま返す）。
  }

  return jsonResponse_(result);
}

/**
 * キーの前後の空白を除き、大文字にそろえ、ハイフンの有無も吸収する。Keysシートに記録された
 * キー（ハイフン入りの表示形式）と、アプリから送られてくる値（ハイフン無しが基本だが、将来
 * ハイフン入りで送られてきても問題なく照合できるようにする）の両方にこの関数を通して比較する。
 */
function normalizeKey_(rawKey) {
  return (rawKey || '').toString().toUpperCase().replace(/[^A-Z0-9]/g, '');
}

/**
 * 台帳（Keysシート）を見て判定し、必要なら使用済みへ更新する。LockService.waitLock済みの状態で
 * 呼ばれる前提（判定〜更新をアトミックに行うため）。
 *
 * 判定ルール:
 *   - 台帳にない                               -> invalid
 *   - 状態が「無効」                             -> revoked
 *   - 未使用                                    -> 使用済みにしてPC識別子・日時を記録 -> ok
 *   - 使用済みでPC識別子が同じ（同じPCへの再インストール） -> ok
 *   - 使用済みでPC識別子が違う                    -> used
 */
function judgeAndRecordKey_(normalizedKey, machineId) {
  if (!normalizedKey) {
    return { status: 'invalid', message: 'プロダクトキーが正しくありません。' };
  }

  var sheet = getKeysSheet_();
  var values = sheet.getDataRange().getValues();

  for (var row = 1; row < values.length; row += 1) {
    var storedKey = normalizeKey_(values[row][0]);
    if (storedKey !== normalizedKey) {
      continue;
    }

    var status = (values[row][1] || '').toString().trim();
    var rowNumber = row + 1; // getValues()は0始まり、シートの行番号は1始まり

    if (status === KEY_STATUS_REVOKED) {
      return { status: 'revoked', message: 'このプロダクトキーは無効になっています。' };
    }

    if (status === KEY_STATUS_USED) {
      var storedMachineId = (values[row][2] || '').toString().trim();
      if (storedMachineId === machineId) {
        return { status: 'ok', message: '認証が完了しました。' };
      }
      return { status: 'used', message: 'このプロダクトキーは使用済みです。' };
    }

    // 未使用（列Bが空の場合も未使用として扱う。手動でKeysシートへ行を追加した際に列Bの入力を
    // 忘れても、意図通り「未使用」から始められるようにするための救済措置）。
    if (status === KEY_STATUS_UNUSED || status === '') {
      sheet.getRange(rowNumber, 2).setValue(KEY_STATUS_USED); // B列
      sheet.getRange(rowNumber, 3).setValue(machineId); // C列
      sheet.getRange(rowNumber, 4).setValue(new Date()); // D列
      return { status: 'ok', message: '認証が完了しました。' };
    }

    // 列Bに想定外の値が入っている（手入力ミス等）。誤って有効化してしまわないよう、安全側に
    // 倒してinvalidではなくerrorとして扱い、Logシートから気付けるようにする。
    return { status: 'error', message: 'このキーの状態（' + status + '）を判定できません。Keysシートの状態列を確認してください。' };
  }

  return { status: 'invalid', message: 'プロダクトキーが正しくありません。' };
}

function appendLogRow_(normalizedKey, machineId, status, appVersion) {
  var sheet = getLogSheet_();
  sheet.appendRow([new Date(), normalizedKey, machineId, status, appVersion]);
}

function jsonResponse_(result) {
  return ContentService.createTextOutput(JSON.stringify(result)).setMimeType(ContentService.MimeType.JSON);
}

function getKeysSheet_() {
  var sheet = SpreadsheetApp.getActiveSpreadsheet().getSheetByName(KEYS_SHEET_NAME);
  if (!sheet) {
    throw new Error('"' + KEYS_SHEET_NAME + '" シートが見つかりません。');
  }
  return sheet;
}

function getLogSheet_() {
  var sheet = SpreadsheetApp.getActiveSpreadsheet().getSheetByName(LOG_SHEET_NAME);
  if (!sheet) {
    throw new Error('"' + LOG_SHEET_NAME + '" シートが見つかりません。');
  }
  return sheet;
}

// ---------------------------------------------------------------------------
// キー発行機能（スプレッドシートのカスタムメニュー「ライセンス」→「キーを発行」）
// ---------------------------------------------------------------------------

/**
 * スプレッドシートを開いたときに自動実行され、カスタムメニューを追加する。
 */
function onOpen() {
  SpreadsheetApp.getUi()
    .createMenu('ライセンス')
    .addItem('キーを発行', 'showIssueKeysPrompt_')
    .addToUi();
}

/**
 * 「ライセンス」→「キーを発行」から呼ばれる。発行数を聞いて、Keysシートへ未使用のキーを
 * 追加する。
 */
function showIssueKeysPrompt_() {
  var ui = SpreadsheetApp.getUi();
  var response = ui.prompt('キーを発行', '発行する数を入力してください（1〜500）', ui.ButtonSet.OK_CANCEL);
  if (response.getSelectedButton() !== ui.Button.OK) {
    return;
  }

  var count = parseInt(response.getResponseText(), 10);
  if (!count || count <= 0 || count > 500) {
    ui.alert('1〜500の範囲の半角数字を入力してください。');
    return;
  }

  var memoResponse = ui.prompt('メモ（任意）', 'E列に記録するメモ（顧客名など）。不要なら空のままOKしてください。', ui.ButtonSet.OK_CANCEL);
  var memo = memoResponse.getSelectedButton() === ui.Button.OK ? memoResponse.getResponseText() : '';

  var keys = issueKeys_(count, memo);

  var preview = keys.slice(0, 5).join('\n') + (keys.length > 5 ? '\n…他 ' + (keys.length - 5) + '件' : '');
  ui.alert(count + '件のキーを発行しました。Keysシートをご確認ください。\n\n' + preview);
}

/**
 * count件の未使用キーを生成してKeysシートへ追加し、発行した文字列（ハイフン入り表示形式）の
 * 配列を返す。既存キーとの重複は、都度Keysシート全体を読み直して確認する（同時実行は
 * showIssueKeysPrompt_がUIから1人ずつ呼ぶ想定のため、doPost側のLockServiceのような排他制御は
 * 行っていない）。
 */
function issueKeys_(count, memo) {
  var sheet = getKeysSheet_();
  var existingKeys = {};
  var existingValues = sheet.getDataRange().getValues();
  for (var row = 1; row < existingValues.length; row += 1) {
    var existing = normalizeKey_(existingValues[row][0]);
    if (existing) {
      existingKeys[existing] = true;
    }
  }

  var issued = [];
  var rowsToAppend = [];
  for (var i = 0; i < count; i += 1) {
    var formatted;
    var normalized;
    do {
      formatted = generateFormattedKey_();
      normalized = normalizeKey_(formatted);
    } while (existingKeys[normalized]); // 既存キーとの重複を避ける（31^20通りのため実際にはほぼ発生しない）

    existingKeys[normalized] = true;
    issued.push(formatted);
    rowsToAppend.push([formatted, KEY_STATUS_UNUSED, '', '', memo || '']);
  }

  if (rowsToAppend.length > 0) {
    var startRow = sheet.getLastRow() + 1;
    sheet.getRange(startRow, 1, rowsToAppend.length, 5).setValues(rowsToAppend);
  }

  return issued;
}

/**
 * XXXXX-XXXXX-XXXXX-XXXXX形式（20文字、ハイフン込みで24文字）のキーを1件、推測されにくい
 * 乱数で生成する。
 */
function generateFormattedKey_() {
  var body = secureRandomAlphabetString_(KEY_GROUP_COUNT * KEY_GROUP_LENGTH);
  var groups = [];
  for (var i = 0; i < body.length; i += KEY_GROUP_LENGTH) {
    groups.push(body.substring(i, i + KEY_GROUP_LENGTH));
  }
  return groups.join('-');
}

/**
 * KEY_ALPHABET（31文字）からlength文字を、棄却サンプリングで偏りなく選ぶ。Utilities.getUuid()
 * はUUID v4（暗号学的に十分な品質の乱数源）を返すため、これを16進バイト列として使い、
 * 31で割り切れる範囲（0〜247）のバイトだけを採用することで、Math.random()よりも推測されにくい
 * 乱数にしている。
 */
function secureRandomAlphabetString_(length) {
  var maxUnbiasedByte = Math.floor(256 / KEY_ALPHABET.length) * KEY_ALPHABET.length; // 248
  var chars = [];

  while (chars.length < length) {
    var hex = Utilities.getUuid().replace(/-/g, ''); // 16進32桁 = 16バイト分のUUID v4
    for (var i = 0; i + 2 <= hex.length && chars.length < length; i += 2) {
      var byteValue = parseInt(hex.substr(i, 2), 16);
      if (byteValue >= maxUnbiasedByte) {
        continue; // 棄却サンプリング：偏りが出る範囲のバイトは使わず読み進める
      }
      chars.push(KEY_ALPHABET.charAt(byteValue % KEY_ALPHABET.length));
    }
  }

  return chars.join('');
}

// ---------------------------------------------------------------------------
// スプレッドシートの初期セットアップ（任意の補助関数。README.md参照）
// ---------------------------------------------------------------------------

/**
 * Keys・Logシートが無ければ、見出し行付きで作成する。初回セットアップ時にエディタから1回だけ
 * 実行すれば、README.mdの手順で手作業でシートと見出しを作る代わりにできる（どちらでもよい）。
 */
function setupSheets_() {
  var spreadsheet = SpreadsheetApp.getActiveSpreadsheet();

  var keysSheet = spreadsheet.getSheetByName(KEYS_SHEET_NAME) || spreadsheet.insertSheet(KEYS_SHEET_NAME);
  if (keysSheet.getRange(1, 1).getValue() === '') {
    keysSheet.getRange(1, 1, 1, 5).setValues([['プロダクトキー', '状態', 'PC識別子', '使用日時', 'メモ']]);
  }

  var logSheet = spreadsheet.getSheetByName(LOG_SHEET_NAME) || spreadsheet.insertSheet(LOG_SHEET_NAME);
  if (logSheet.getRange(1, 1).getValue() === '') {
    logSheet.getRange(1, 1, 1, 5).setValues([['日時', 'キー', 'PC識別子', '結果', 'アプリのバージョン']]);
  }

  SpreadsheetApp.getUi().alert('Keys・Logシートを用意しました。');
}

// ---------------------------------------------------------------------------
// エディタから直接実行できるテスト用関数（README.md「動作確認」参照）
// ---------------------------------------------------------------------------

/**
 * Apps Scriptエディタの関数選択ドロップダウンからtestJudgeKeyLogic_を選び、実行（▷）すると、
 * 実際のHTTPリクエストを送らずに判定ロジックだけを試せる。結果はエディタの「実行ログ」
 * （表示 → 実行数、または実行ログパネル）に出る。
 *
 * 事前準備: Keysシートに、このテストのためだけの架空のキーを1行追加しておく
 * （例: A列="TEST1-TEST1-TEST1-TEST1", B列="未使用"）。実在のキーに対して実行すると、
 * 本当に使用済みにしてしまうため、必ずテスト専用の行で行うこと。
 */
function testJudgeKeyLogic_() {
  var testKey = 'TEST1-TEST1-TEST1-TEST1'; // 事前にKeysシートへ未使用で追加しておく架空のキー
  var testMachineId = 'TEST-MACHINE-ID-0001';

  Logger.log('1回目（未使用のはず） -> %s', JSON.stringify(judgeAndRecordKey_(normalizeKey_(testKey), testMachineId)));
  Logger.log('2回目・同じPC（okのはず） -> %s', JSON.stringify(judgeAndRecordKey_(normalizeKey_(testKey), testMachineId)));
  Logger.log('3回目・別のPC（usedのはず） -> %s', JSON.stringify(judgeAndRecordKey_(normalizeKey_(testKey), 'TEST-MACHINE-ID-0002')));
  Logger.log('存在しないキー（invalidのはず） -> %s', JSON.stringify(judgeAndRecordKey_(normalizeKey_('NOPE1-NOPE1-NOPE1-NOPE1'), testMachineId)));
}

/**
 * doPostをエディタから直接呼び、実際のHTTPリクエスト相当の形（JSON文字列のpostData）で
 * 試す。testJudgeKeyLogic_と同様、事前にKeysシートへテスト専用のキーを追加しておくこと。
 */
function testDoPostLocally_() {
  var fakeEvent = {
    postData: {
      contents: JSON.stringify({
        key: 'TEST2-TEST2-TEST2-TEST2',
        machineId: 'TEST-MACHINE-ID-0003',
        appVersion: '0.0.0-test',
      }),
    },
  };

  var response = doPost(fakeEvent);
  Logger.log(response.getContent());
}
