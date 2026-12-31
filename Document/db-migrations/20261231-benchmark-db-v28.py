"""Benchmark.db を版27から版28へ移行する(Partitioned の2タブの表を追加)。

版28の変更:
  - Tsavorite を製品から消したので、保存層の2タブを Partitioned(Seamless) と Partitioned(System) に替えた。
    その表とビューを作る。
  - Tsavorite の2つの表とビューは、過去の計測結果として、そのまま残す。画面には出ない。
  - user_version を28にする。

UI は版や形状が合わない DB を見つけるとバックアップして作り直す。既存の計測結果を残すには、
新しい UI を起動する前にこのスクリプトを実行する。

使い方:
  python Document/db-migrations/20261231-benchmark-db-v28.py [Benchmark.db のパス]
  既定のパスは <リポジトリ>/Work/UI/Benchmark.db。

手順は版27の台本と同じ。動いている UI / Worker が無いことを確かめ、Work/UI/backup/ へ複製してから移行する。
"""

import datetime
import importlib.util
import os
import sqlite3
import sys

元の版 = 27
新しい版 = 28
追加する表 = [
    ("Partitioned(Seamless)", ["FLinq", "Partitioned(Seamless)"]),
    ("Partitioned(System)", ["FLinq", "Partitioned(System)"]),
]


def 前の台本を読む():
    場所 = os.path.join(os.path.dirname(os.path.abspath(__file__)), "20261002-benchmark-db-v27.py")
    仕様 = importlib.util.spec_from_file_location("benchmark_db_v27", 場所)
    台本 = importlib.util.module_from_spec(仕様)
    仕様.loader.exec_module(台本)
    return 台本


def 形状を検査(前, 接続):
    if 接続.execute("PRAGMA user_version;").fetchone()[0] != 新しい版:
        raise RuntimeError("user_version が28になっていません。")
    for 表名, 列見出し in [項目 for 項目 in 前.版27の表一覧 if not 項目[0].startswith("Tsavorite")] + 追加する表:
        if not 前.表がある(接続, 表名) or not 前.表がある(接続, 表名 + "View", "view"):
            raise RuntimeError("表かビューがありません: " + 表名)
        if 前.列一覧(接続, 表名) != 前.期待列一覧(列見出し):
            raise RuntimeError("列の並びが版28と一致しません: " + 表名)
        接続.execute(f"SELECT * FROM {前.引用(表名 + 'View')} LIMIT 1;").fetchall()


def main():
    前 = 前の台本を読む()
    リポジトリ = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    既定DBパス = os.path.join(リポジトリ, "Work", "UI", "Benchmark.db")
    DBパス = sys.argv[1] if len(sys.argv) > 1 else 既定DBパス
    if not os.path.exists(DBパス):
        raise SystemExit("DB がありません: " + DBパス)
    if os.path.normcase(os.path.abspath(DBパス)) == os.path.normcase(既定DBパス):
        前.UIとWorkerの停止を確認()

    接続 = sqlite3.connect(DBパス, isolation_level=None)
    try:
        版 = 接続.execute("PRAGMA user_version;").fetchone()[0]
        if 版 == 新しい版:
            形状を検査(前, 接続)
            print("すでに版28です。形状も一致しました: " + DBパス)
            return
        if 版 != 元の版:
            raise SystemExit(f"版{元の版}の DB だけを移行できます。実際の版={版}")
        前.形状を検査(接続)
        if 接続.execute("PRAGMA wal_checkpoint(TRUNCATE);").fetchone()[0] != 0:
            raise SystemExit("WAL の書き戻しが他の接続に妨げられました。UI / Worker を止めてから再実行してください。")

        時刻 = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
        バックアップ先 = os.path.join(os.path.dirname(DBパス), "backup", f"Benchmark.v{元の版}.{時刻}.db")
        os.makedirs(os.path.dirname(バックアップ先), exist_ok=True)
        元の行数 = 前.行数一覧(接続)
        バックアップ = sqlite3.connect(バックアップ先)
        try:
            接続.backup(バックアップ)
            if バックアップ.execute("PRAGMA integrity_check;").fetchone()[0] != "ok":
                raise SystemExit("バックアップの integrity_check に失敗しました: " + バックアップ先)
            if 前.行数一覧(バックアップ) != 元の行数:
                raise SystemExit("バックアップの行数が元と一致しません: " + バックアップ先)
        finally:
            バックアップ.close()
        print("バックアップ: " + バックアップ先)

        接続.execute("BEGIN IMMEDIATE;")
        try:
            for 表名, 列見出し in 追加する表:
                前.表を作成(接続, 表名, 列見出し)
                前.ビューを作成(接続, 表名, 列見出し)
            接続.execute(f"PRAGMA user_version={新しい版};")
            形状を検査(前, 接続)
            for 表名, 件数 in 元の行数.items():
                if 接続.execute(f"SELECT COUNT(*) FROM {前.引用(表名)};").fetchone()[0] != 件数:
                    raise RuntimeError("移行中に行数が変わりました: " + 表名)
            接続.execute("COMMIT;")
        except BaseException:
            接続.execute("ROLLBACK;")
            raise
        if 接続.execute("PRAGMA integrity_check;").fetchone()[0] != "ok":
            raise SystemExit("移行後の integrity_check に失敗しました。バックアップから戻してください: " + バックアップ先)
        print("版28へ移行しました: " + DBパス)
    finally:
        接続.close()


if __name__ == "__main__":
    main()
