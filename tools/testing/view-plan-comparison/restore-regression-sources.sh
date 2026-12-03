#!/bin/bash
set -eu

manifest=$1
driver=$2
root=$3
target=$4
dotnet_root=$5
test -r "$manifest"
test -r "$driver"
test -d "$target/app"
test -d "$target/run/query-tests"

install -m 644 "$driver" "$target/app/RestoreRegressionSource.dll"
destination="$target/regression-fixtures"
mkdir "$destination"
failure=0
while IFS=$'\t' read -r database source || [ -n "$database" ]; do
    case "$database" in
        AdventureWorks2016_EXT|TPC_C) ;;
        *) printf 'Unknown regression source database: %s\n' "$database" >&2; exit 1 ;;
    esac
    source=${source%$'\r'}
    case "$source" in
        /mnt/[fg]/*.bak) ;;
        *) printf 'Invalid backup location for %s\n' "$database" >&2; exit 1 ;;
    esac

    backup="$destination/$database.bak"
    if [ -e "$backup" ]; then
        printf 'Duplicate regression source database: %s\n' "$database" >&2
        exit 1
    fi
    if ! install -m 644 "$source" "$backup"; then
        failure=1
        continue
    fi
    sha256sum "$backup"

    if ! chroot "$root" "$dotnet_root/dotnet" exec \
        --runtimeconfig "$target/app/Database.Query.Tests.runtimeconfig.json" \
        --depsfile "$target/app/Database.Query.Tests.deps.json" \
        "$target/app/RestoreRegressionSource.dll" "$database" "$backup"; then
        failure=1
    fi
done < "$manifest"
exit "$failure"
