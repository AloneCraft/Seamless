# Run inside the existing exclusive one-CPU comparison, after its main arm.
# Each database supplies its own training rows and a separate validation store.
fiscal_families() {
  local train="$1" validate="$2" db failed=0
  install -m 644 "$train/Compare.dll" "$target/app/FiscalTrain.dll" || return 1
  install -m 644 "$validate/Compare.dll" "$target/app/FiscalValidate.dll" || return 1
  install -m 644 "$repo/bin/flinq-lookup-reuse/fiscal-push/db-views.cs" "$target/app/reference-views.cs" || return 1
  for db in AdventureWorksDW2017 AdventureWorksDW2019 AdventureWorksDW2022 AdventureWorksDW2025; do
    fiscal_fixture "$db" || failed=1
  done
  return "$failed"
}

fiscal_fixture() {
    local db="$1" directory profile
    directory="$target/run/fiscal-training/$db"
    mkdir -p "$directory" || return 1
    SEAMLESS_NATIVE_PERFORMANCE_PROFILE_MEMORY=0 SEAMLESS_TEST_DATA_ROOT="$directory" SEAMLESS_NATIVE_PERFORMANCE_DATABASE="$db" \
      chroot "$root" "$DOTNET_ROOT/dotnet" exec --runtimeconfig "$target/app/Database.Query.Tests.runtimeconfig.json" \
      --depsfile "$target/app/Database.Query.Tests.deps.json" "$target/app/FiscalTrain.dll" > "$directory/driver.log" 2>&1 || return 1
    local logs=("$directory"/native-query-performance-*/measurements.txt)
    [[ ${#logs[@]} == 1 && -f "${logs[0]}" ]] || return 1
    profile="$(dirname "${logs[0]}")/join-training.json"
    python3 -B "$repo/tools/testing/view-plan-comparison/paired_report.py" "${logs[0]}" "$directory/training-summary.json" > "$directory/pairs.log" || return 1
    python3 -c 'import json,sys
from pathlib import Path
s=json.loads(Path(sys.argv[1]).read_text())
assert all(s["fullMultiset"].get(a) for a in ("current","fixed"))
Path(sys.argv[2]).write_text("manual-and-measured" if s["fixedFasterInBothOrders"] else "manual")' "$directory/training-summary.json" "$target/app/validation-scope.txt" || return 1
    install -m 644 "$profile" "$target/app/join-training.json" || return 1
    directory="$target/run/fiscal-validation/$db"
    mkdir -p "$directory" || return 1
    SEAMLESS_NATIVE_PERFORMANCE_PROFILE_MEMORY=0 SEAMLESS_TEST_DATA_ROOT="$directory" SEAMLESS_NATIVE_PERFORMANCE_DATABASE="$db" \
      chroot "$root" "$DOTNET_ROOT/dotnet" exec --runtimeconfig "$target/app/Database.Query.Tests.runtimeconfig.json" \
      --depsfile "$target/app/Database.Query.Tests.deps.json" "$target/app/FiscalValidate.dll" > "$directory/driver.log" 2>&1 || return 1
}
