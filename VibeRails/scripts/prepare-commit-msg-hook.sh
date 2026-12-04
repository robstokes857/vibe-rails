#!/bin/sh
# Vibe Rails Prepare-Commit-Msg Hook
# VibeRails Hook Version: __VIBERAILS_HOOK_VERSION__
# Refuses a commit whose pre-commit and commit-msg checks were skipped.
# Installed by VibeRails - use the dashboard to repair or remove this section.

VIBERAILS_EXECUTABLE='__VIBERAILS_EXECUTABLE__'
VIBERAILS_EXECUTABLE_ARGUMENT='__VIBERAILS_EXECUTABLE_ARGUMENT__'
VIBERAILS_CHAINED_HOOK='__VIBERAILS_CHAINED_HOOK__'

viberails_run() {
    if [ -n "$VIBERAILS_EXECUTABLE" ] && [ -f "$VIBERAILS_EXECUTABLE" ] &&
       { [ -z "$VIBERAILS_EXECUTABLE_ARGUMENT" ] || [ -f "$VIBERAILS_EXECUTABLE_ARGUMENT" ]; }; then
        if [ -n "$VIBERAILS_EXECUTABLE_ARGUMENT" ]; then
            "$VIBERAILS_EXECUTABLE" "$VIBERAILS_EXECUTABLE_ARGUMENT" "$@"
        else
            "$VIBERAILS_EXECUTABLE" "$@"
        fi
        return $?
    fi

    if command -v vb >/dev/null 2>&1; then
        vb "$@"
        return $?
    fi
    return 127
}

# Git runs this hook for every commit, including one it was told to make without hooks. That
# option skips pre-commit and commit-msg together, and those two are where Git Guard checks a
# commit. A pre-commit check that passes leaves a one-line note in the git directory; a plain
# commit or amend that arrives here without the note had its checks skipped, and vb refuses it.
#
# The common case costs no program launch: the note is read and used up with shell builtins.
# Everything else is decided by vb, which finds the git directory through git. The directory
# guessed here is only ever used to say yes early: Git exports GIT_DIR to a hook whenever the
# git directory is not ./.git (a linked worktree, a submodule).
#
# Git also runs this hook, without pre-commit, while it replays or merges commits (rebase,
# cherry-pick, revert, merge, a squash). Those are left alone, and tested for first so a
# rebase does not start vb once for every commit it picks.
viberails_git_dir=${GIT_DIR:-.git}
viberails_pass="$viberails_git_dir/viberails-pre-commit-pass"
viberails_ask=1

case "${2:-}" in
    merge|squash) viberails_ask= ;;
esac

# Git hands this hook COMMIT_EDITMSG when it makes a commit. Another file is a tool preparing a
# message outside a commit: Git GUI runs this hook on PREPARE_COMMIT_MSG when it opens, with no
# pre-commit check before it, and quits if the hook fails. Such a run is left alone, and it must
# not use up the note of a commit that is under way.
case "${1:-}" in
    COMMIT_EDITMSG|*/COMMIT_EDITMSG|*\\COMMIT_EDITMSG) ;;
    *) viberails_ask= ;;
esac

if [ -n "$viberails_ask" ] &&
   { [ -f "$viberails_git_dir/MERGE_MSG" ] || [ -d "$viberails_git_dir/rebase-merge" ] ||
     [ -d "$viberails_git_dir/rebase-apply" ]; }; then
    viberails_ask=
fi

if [ -n "$viberails_ask" ] && [ -s "$viberails_pass" ]; then
    viberails_pass_format=
    viberails_pass_kind=
    read -r viberails_pass_format viberails_pass_kind viberails_pass_rest < "$viberails_pass" 2>/dev/null || true
    # "staged" is a pass for staged changes, and using it up here is the whole check. Any other
    # note (a commit with nothing staged, a format this script does not know) is for vb to judge.
    # The note is emptied with `true`, not `:`. A failed redirection on `:`, a special builtin,
    # makes a POSIX shell exit, and that would stop the commit.
    if [ "$viberails_pass_format" = v1 ] && [ "$viberails_pass_kind" = staged ]; then
        true 2>/dev/null > "$viberails_pass" || true
        viberails_ask=
    fi
fi

if [ -n "$viberails_ask" ]; then
    viberails_run --vca-hook prepare-commit-msg --commit-message "$1" ${2:+--commit-source "$2"}
    # Only vb's own refusal (exit code 3) stops the commit. A VibeRails that is missing, fails
    # to start or is an older version cannot have left a note from pre-commit either, and the
    # pre-commit hook already says how to repair it.
    if [ "$?" -eq 3 ]; then
        exit 1
    fi
fi

if [ -n "$VIBERAILS_CHAINED_HOOK" ] && [ -f "$VIBERAILS_CHAINED_HOOK" ]; then
    "$VIBERAILS_CHAINED_HOOK" "$@"
    viberails_exit_code=$?
    if [ "$viberails_exit_code" -ne 0 ]; then
        exit "$viberails_exit_code"
    fi
fi

# End Vibe Rails Hook
