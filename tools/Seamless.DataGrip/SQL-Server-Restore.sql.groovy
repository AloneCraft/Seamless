import com.intellij.database.model.basic.BasicTableColumn
import com.intellij.database.remote.jdbc.LobInfo
import com.intellij.database.util.DasUtil

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.sql.Blob
import java.sql.Clob
import java.util.HexFormat

// DataGrip のデータ抽出スクリプト。復元用 DDL または表の行を SQL Server 向けに書き出す。
if (!DIALECT.getDbms().isMicrosoft() || TRANSPOSED) {
    throw new IllegalArgumentException('SQL Server 互換の接続を選び、行と列を入れ替えずに出力してください。')
}

if (TABLE == null) {
    if (COLUMNS.collect { it.name() } != ['phase', 'ddl']) {
        throw new IllegalArgumentException('表、または sys.sp_seamless_script_schema の結果を出力してください。')
    }
    Map<String, String> phases = [:]
    ROWS.each { row ->
        def phase = row.value(COLUMNS[0])
        def ddl = readValue(row.value(COLUMNS[1]), 'DDL')
        if (!(phase in ['before_data', 'after_data']) || !(ddl instanceof String) || phases.containsKey(phase)) {
            throw new IllegalArgumentException('前半と後半の DDL を一度ずつ取得してください。')
        }
        if ((!ddl.isEmpty() && !ddl.trim().endsWith('\nGO')) || (phase == 'before_data' && ddl.isEmpty())) {
            throw new IllegalArgumentException('DDL が最後の GO まで取得できていません。')
        }
        phases[phase] = ddl
    }
    if (phases.size() != 2) {
        throw new IllegalArgumentException('前半と後半の両方を選んで出力してください。')
    }
    OUT.append(phases.before_data).append('\n-- DataGrip が出力した INSERT をここに追加する\n')
       .append(phases.after_data)
    return
}
def schema = TABLE.getDasParent()
if (schema == null || COLUMNS.isEmpty()) {
    throw new IllegalArgumentException('スキーマに属する表と出力する列を選んでください。')
}

String destination = quoteName(schema.getName()) + '.' + quoteName(TABLE.getName())
def tableColumns = DasUtil.getColumns(TABLE).toList()
def identity = tableColumns.find { column ->
    if (column instanceof BasicTableColumn && column.isAutoInc()) {
        return true
    }
    // JDBC の同期では採番フラグがモデルに反映されず、SQL Server の型名に残ることがある。
    def type = column.getDataType()
    return type != null && (type.schemaName == null || type.schemaName.equalsIgnoreCase('sys')) &&
        type.typeName ==~ /(?i)(tinyint|smallint|int|bigint|decimal|numeric) identity/
}
if (identity != null && !COLUMNS.any { it.name() == identity.getName() }) {
    throw new IllegalArgumentException(destination + '.' + quoteName(identity.getName()) + ' を出力する列に含めてください。')
}
Set<String> generatedNames = tableColumns.findAll { column ->
    def type = column.getDataType()
    column.isComputed() || (type != null && (type.schemaName == null || type.schemaName.equalsIgnoreCase('sys')) &&
        type.typeName.toLowerCase(Locale.ROOT) in ['rowversion', 'timestamp'])
}.collect { it.getName() }.toSet()
def insertColumns = COLUMNS.findAll { !generatedNames.contains(it.name()) }
if (insertColumns.isEmpty() && generatedNames.size() != tableColumns.size()) {
    throw new IllegalArgumentException(destination + ' で復元する列を選んでください。')
}
String columns = insertColumns.collect { column -> quoteName(column.name()) }.join(', ')
boolean wroteRows = false
ROWS.each { row ->
    String values = insertColumns.collect { column ->
        def value = readValue(row.value(column), destination + '.' + quoteName(column.name()))
        if (value == null) {
            return 'NULL'
        }
        if (value instanceof byte[]) {
            return '0x' + HexFormat.of().formatHex(value)
        }
        String formatted = FORMATTER.formatValue(value, column)
        if (!FORMATTER.isStringLiteral(value, column)) {
            return formatted
        }
        if (formatted.contains('\r') || formatted.contains('\n')) {
            return multilineLiteral(formatted)
        }
        return "N'" + formatted.replace("'", "''") + "'"
    }.join(', ')
    if (!wroteRows && identity != null) {
        OUT.append('SET IDENTITY_INSERT ').append(destination).append(' ON;\nGO\n')
    }
    OUT.append('INSERT INTO ').append(destination)
    if (insertColumns.isEmpty()) {
        OUT.append(' DEFAULT VALUES;\nGO\n')
    } else {
        OUT.append(' (').append(columns).append(') VALUES (').append(values).append(');\nGO\n')
    }
    wroteRows = true
}
if (wroteRows && identity != null) {
    OUT.append('SET IDENTITY_INSERT ').append(destination).append(' OFF;\nGO\n')
}

static String quoteName(String name) {
    return '[' + name.replace(']', ']]') + ']'
}

static Object readValue(Object value, String location) {
    if (value instanceof LobInfo && value.isTruncated()) {
        throw new IllegalArgumentException(location + ' の値が途中までしか読み込まれていません。DataGrip の値の読み込み上限を確認し、もう一度出力してください。')
    }
    if (value instanceof LobInfo.FileBlobInfo || value instanceof LobInfo.FileClobInfo) {
        throw new IllegalArgumentException(location + ' のファイル参照は SQL 値として保存できません。確定済みの値を再取得してください。')
    }
    if (value instanceof LobInfo.BlobInfo || value instanceof LobInfo.ClobInfo) {
        return value.data
    }
    // DataGrip の書式変換は JDBC の LOB を表示用の上限までしか読まない。
    if (value instanceof Blob) {
        int length = Math.toIntExact(value.length())
        return length == 0 ? new byte[0] : value.getBytes(1L, length)
    }
    if (value instanceof Clob) {
        int length = Math.toIntExact(value.length())
        return length == 0 ? '' : value.getSubString(1L, length)
    }
    return value
}

static String multilineLiteral(String text) {
    // SQL ファイルを実行する際に行末が変換されても、値の UTF-16 コード単位は保つ。
    ByteBuffer bytes = ByteBuffer.allocate(Math.multiplyExact(text.length(), 2)).order(ByteOrder.LITTLE_ENDIAN)
    for (int i = 0; i < text.length(); i++) {
        bytes.putChar(text.charAt(i))
    }
    return 'CAST(0x' + HexFormat.of().formatHex(bytes.array()) + ' AS nvarchar(max))'
}
