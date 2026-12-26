#!/bin/sh
set -eu

binary=$1
root=$2

copy_path() {
    source_path=$1
    [ -e "$source_path" ] || return 0

    destination="$root$source_path"
    mkdir -p "$(dirname "$destination")"

    if [ -L "$source_path" ]; then
        cp -P "$source_path" "$destination"
        link_target=$(readlink "$source_path")
        case "$link_target" in
            /*) resolved_target=$link_target ;;
            *) resolved_target="$(dirname "$source_path")/$link_target" ;;
        esac
        copy_path "$resolved_target"
    elif [ -f "$source_path" ]; then
        cp -P "$source_path" "$destination"
    fi
}

copy_path "$binary"
lddtree -l "$binary" | while IFS= read -r dependency; do
    case "$dependency" in
        /*) copy_path "$dependency" ;;
    esac
done
