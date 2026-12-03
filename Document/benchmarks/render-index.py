from pathlib import Path
import json
import re

document = Path(__file__).resolve().parent.parent
downloads = document / "downloads/benchmarks"
raw = json.loads((downloads / "linq-results.json").read_text(encoding="utf-8-sig"))
context = json.loads((downloads / "linq-environment.json").read_text(encoding="utf-8-sig"))
rows = {row["Method"]: row for row in raw["Benchmarks"]}
names = {"StandardLinq": "標準 LINQ", "ZLinq": "ZLinq", "FLinq": "Seamless FLinq"}
if set(rows) != set(names):
    raise ValueError("3実装の測定結果が必要です。")
maximum = max(row["Statistics"]["Mean"] for row in rows.values())
db = json.loads((downloads / "adventureworks-results.json").read_text(encoding="utf-8-sig"))
fence = chr(96) * 3
lines = ["## 整数10万件を絞り込み、合計する", "",
    "同じ配列から正の整数を選び、各値を long で2倍して合計します。3実装とも 2,499,950,000 を返します。", "",
    '<div class="benchmark-bars" aria-label="平均実行時間の比較">']
for key, label in names.items():
    mean = rows[key]["Statistics"]["Mean"]
    lines.append(f'<div><span>{label}</span><meter min="0" max="{maximum:.9f}" value="{mean:.9f}" aria-label="{label}の平均実行時間 {mean / 1000:.2f} マイクロ秒"></meter></div>')
lines.extend(["</div>", "", "| 実装 | 平均時間（µs） | 誤差（±µs） | 割り当て（B/回） |",
              "| --- | ---: | ---: | ---: |"])
for key, label in names.items():
    row = rows[key]
    stats = row["Statistics"]
    margin = stats["ConfidenceInterval"]["Margin"]
    lines.append(f'| {label} | {stats["Mean"] / 1000:.2f} | {margin / 1000:.2f} | {row["Memory"]["BytesAllocatedPerOperation"]} |')
lines.extend(["",
    f'{context["cpu"]} · {context["os"]} · .NET SDK {context["sdk"]}／{context["runtime"]} · {context["date"]} · Seamless {context["seamless"]}。',
    "誤差は BenchmarkDotNet の 99.9% 信頼区間の半幅です。短時間の計測のため、差は測定誤差と併せて読んでください。", "",
    "- [このベンチマークを再計測する（ZIP）](downloads/benchmarks/linq-comparison.zip)",
    "- [測定結果（JSON）](downloads/benchmarks/linq-results.json)",
    "- [測定条件・SHA-256・ビューの再現手順](performance/トップページの比較を再現する.md)", "",
    "## 同じ営業担当者ビューを SQL と C# で読む", "",
    "AdventureWorks2016 の Sales.vSalesPerson と、Seamless が同じ基表から組み立てた型付きビューを比較しました。", "",
    fence + "sql", "SELECT BusinessEntityID, SalesQuota, SalesYTD", "FROM Sales.vSalesPerson;", fence, "",
    fence + "csharp", "await using var reader = await db.BeginReadOnlyTransactionAsync();",
    "var rows = reader.SalesPeopleView().ToArray();", fence, "",
    f'**全{db["Rows"]}行が一致**。売上目標が NULL の行は {db["NullQuota"]} 行ありました。', "",
    "| 担当者ID | 売上目標 | 年間累計売上 |", "| ---: | ---: | ---: |"])
for row in db["Examples"]:
    quota = "NULL" if row["SalesQuota"] is None else f'{row["SalesQuota"]:.4f}'
    lines.append(f'| {row["BusinessEntityID"]} | {quota} | {row["SalesYTD"]:.4f} |')
lines.extend(["", "[ビュー照合の再現手順](performance/トップページの比較を再現する.md#ビュー照合を再現する)"])
start, end = "<!-- benchmark-examples:start -->", "<!-- benchmark-examples:end -->"
index = document / "index.md"
text = index.read_text(encoding="utf-8-sig")
block = start + "\n\n" + "\n".join(lines) + "\n\n" + end
if start in text:
    text = re.sub(re.escape(start) + r".*?" + re.escape(end), lambda _: block, text, flags=re.S)
else:
    marker = "\n---\n"
    text = text.replace(marker, "\n" + block + "\n" + marker, 1)
index.write_text(text, encoding="utf-8")
