# OracleSyntax

Oracle の SQL と PL/SQL を読む部品です。`Seamless.Database.Oracle` だけが使います。型はどれも外へ公開しません。

| 物 | 中身 |
|---|---|
| `PlSqlLexer.g4`、`PlSqlParser.g4` | 文法。[antlr/grammars-v4](https://github.com/antlr/grammars-v4/tree/master/sql/plsql) のコミット `7c0497a7a23f79a996e9636c5634ee5d0318edbb` を直した物。直した所は `PlSqlParser.g4` の先頭に書く |
| `PlSqlLexerBase.cs`、`PlSqlParserBase.cs` | 文法と一緒に配られている土台。名前空間を付け、`internal` にした |
| `Generated/` | 文法から作った C#。手で直さない |
| `LICENSE.txt` | 文法の使用条件(Apache License 2.0) |

## 文法を直したとき

1. 直した所を `PlSqlParser.g4` の先頭の一覧に書く(使用条件で求められている)。
2. このフォルダーで C# を作り直す。Java と、[ANTLR 4.13.1](https://www.antlr.org/download/antlr-4.13.1-complete.jar) が要る。版は、`OracleSyntax.csproj` の `Antlr4.Runtime.Standard` と同じにする。

```bash
java -jar antlr-4.13.1-complete.jar -Dlanguage=CSharp -no-listener -no-visitor -package Seamless.Database.Oracle.Syntax -o Generated PlSqlLexer.g4 PlSqlParser.g4
rm Generated/*.interp Generated/*.tokens
sed -i 's/^public partial class PlSql/internal partial class PlSql/' Generated/*.cs
```

3. `Database.Query.Tests` の Oracle の試験を流す。実物の Oracle が要る試験もある。
