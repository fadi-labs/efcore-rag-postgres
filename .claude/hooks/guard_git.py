"""Block commits on main, pushes to main, and commands that rewrite history or skip hooks.

Exit 2 blocks the tool call. This catches mistakes, not deliberate evasion: scripts, aliases
and variables are not expanded. Branch protection on GitHub is the real safeguard.
"""

import json
import os
import re
import shlex
import subprocess
import sys

PROTECTED = "main"
SEPARATORS = ";&|()\n"
SHELLS = {"bash", "sh", "pwsh", "powershell", "cmd"}
# Words that can come before the real command.
PREFIXES = {"rtk", "bypass", "sudo", "env", "command", "exec", "time", "then", "do", "else", "!", "{", "}"}
GIT_VALUE_OPTIONS = {"-C", "-c", "--git-dir", "--work-tree", "--namespace"}
COMMIT_VALUE_OPTIONS = {"-m", "-F", "-C", "-c", "-t", "--message", "--file", "--author", "--date", "--template"}
PUSH_VALUE_OPTIONS = {"-o", "--push-option", "--receive-pack", "--exec", "--repo"}
NEW_BRANCH_OPTIONS = {"-c", "-C", "-b", "-B", "--create", "--force-create", "--orphan"}


def git(cwd: str, *args: str) -> str:
    result = subprocess.run(["git", "-C", cwd, *args], capture_output=True, text=True, check=False)
    return result.stdout.strip() if result.returncode == 0 else ""


def tokenize(command: str, powershell: bool) -> list[str]:
    text = command.replace("\r\n", "\n")
    if powershell:
        text = re.sub(r"@(['\"])\n.*?\n\1@", "TEXT", text, flags=re.S)
        text = text.replace("`\n", " ")
    else:
        # Drop heredoc bodies: they are text, not commands.
        text = re.sub(r"<<-?\s*(['\"]?)(\w+)\1([^\n]*)\n(?:.*?\n)?\s*\2(?=\W|$)", r" \3", text, flags=re.S)
        text = text.replace("\\\n", " ")
    text = re.sub(r"\d*>&\d", " ", text).replace("&>", ">")
    try:
        lexer = shlex.shlex(text, posix=True, punctuation_chars=SEPARATORS)
        lexer.whitespace = " \t\r"
        lexer.whitespace_split = True
        lexer.commenters = ""
        if powershell:
            lexer.escape = ""
        return list(lexer)
    except ValueError:  # Unbalanced quotes: ignore quoting, which can only block too much.
        return re.findall(r"[;&|()\n]+|[^\s;&|()]+", re.sub(r"['\"]", " ", text))


def split_options(args: list[str], value_options: set[str]) -> tuple[list[str], list[str]]:
    """Return (options, positionals), without redirections and option values."""
    options: list[str] = []
    positionals: list[str] = []
    rest = iter(args)
    for arg in rest:
        if re.match(r"\d*[<>]", arg):
            if arg[-1] in "<>":
                next(rest, None)
        elif arg == "--":
            positionals.extend(rest)
        elif arg.startswith("-") and len(arg) > 1:
            options.append(arg)
            if arg in value_options:
                next(rest, None)
        else:
            positionals.append(arg)
    return options, positionals


class Guard:
    def __init__(self, cwd: str, powershell: bool = False) -> None:
        self.cwd = cwd
        self.powershell = powershell
        # Per repository: branches we can be on now, and those we can be on if a step failed.
        self.now: dict[str, set[str]] = {}
        self.fallback: dict[str, set[str]] = {}

    def check(self, command: str) -> str | None:
        """Return the reason to block, or None."""
        segment: list[str] = []
        for token in [*tokenize(command, self.powershell), "\n"]:
            if not token or token.strip(SEPARATORS):
                segment.append(token)
                continue
            reason = self.run(segment)
            if reason:
                return reason
            segment = []
            # Only `&&` proves that the previous step worked.
            if "&&" not in token and set(token) & set(";&|\n"):
                self.now = {repo: set(names) for repo, names in self.fallback.items()}
        return None

    def run(self, words: list[str]) -> str | None:
        while words and (words[0] in PREFIXES or re.match(r"\w+=", words[0])):
            words = words[1:]
        if not words:
            return None
        program = re.split(r"[\\/]", words[0])[-1].lower().removesuffix(".exe")
        args = words[1:]
        if program in {"cd", "pushd", "set-location", "sl"}:
            target = next((a for a in args if not a.startswith("-")), "")
            self.cwd = self.resolve(self.cwd, target)
        elif program in SHELLS:
            return next(filter(None, (self.check(a) for a in args if " " in a)), None)
        elif program == "git":
            return self.run_git(args)
        return None

    @staticmethod
    def resolve(cwd: str, target: str) -> str:
        if os.name == "nt":  # Git Bash: /c/github -> c:/github
            target = re.sub(r"^/([a-zA-Z])(?=/|$)", r"\1:/", target)
        path = os.path.join(cwd, os.path.expanduser(target))
        return path if os.path.isdir(path) else cwd

    def run_git(self, args: list[str]) -> str | None:
        cwd = self.cwd
        while args and args[0].startswith("-"):
            if args[0] == "-C" and len(args) > 1:
                cwd = self.resolve(cwd, args[1])
            args = args[2 if args[0] in GIT_VALUE_OPTIONS else 1 :]
        if not args or args[0] not in {"switch", "checkout", "commit", "push"}:
            return None
        verb, args = args[0], args[1:]
        repo = git(cwd, "rev-parse", "--show-toplevel") or cwd
        if repo not in self.now:
            self.now[repo] = {git(cwd, "branch", "--show-current")}
            self.fallback[repo] = set(self.now[repo])
        if verb == "commit":
            return self.commit(args, self.now[repo])
        if verb == "push":
            return self.push(args, self.now[repo])
        branch = self.switch_target(verb, args, cwd)
        if branch is not None:
            self.fallback[repo] |= self.now[repo] | {branch}
            self.now[repo] = {branch}
        return None

    @staticmethod
    def switch_target(verb: str, args: list[str], cwd: str) -> str | None:
        """Return the branch this command moves to, or None if it stays."""
        for option, value in zip(args, args[1:]):
            if option in NEW_BRANCH_OPTIONS:
                return value
        if verb == "checkout" and "--" in args:
            return None  # Restores files.
        options, positionals = split_options(args, set())
        if "--detach" in options or "-d" in options:
            return ""
        if "-" in positionals:
            return git(cwd, "rev-parse", "--abbrev-ref", "@{-1}")
        if len(positionals) != 1:
            return None
        name = positionals[0]
        if verb == "checkout" and name != PROTECTED and not git(cwd, "branch", "--all", "--list", name, f"*/{name}"):
            return None  # A file, not a branch.
        return name

    @staticmethod
    def commit(args: list[str], branches: set[str]) -> str | None:
        options, _ = split_options(args, COMMIT_VALUE_OPTIONS)
        if "--amend" in options:
            return "never amend a commit."
        if "--no-verify" in options or "-n" in options:
            return "never skip the commit hooks."
        if PROTECTED in branches:
            return "never commit on main. Create a branch first and chain it with &&."
        return None

    @staticmethod
    def push(args: list[str], branches: set[str]) -> str | None:
        options, positionals = split_options(args, PUSH_VALUE_OPTIONS)
        refspecs = positionals[1:]
        if any(o.startswith("--force") or re.match(r"-[a-zA-Z]*f", o) for o in options) or any(
            r.startswith("+") for r in refspecs
        ):
            return "never force-push."
        if {"--all", "--branches", "--mirror"} & set(options):
            return "push one branch by name, not all of them."
        if not refspecs and "--tags" not in options:
            refspecs = ["HEAD"]
        for refspec in refspecs:
            target = refspec.split(":")[-1].removeprefix("refs/heads/")
            targets = branches if target in {"HEAD", "@"} else {target}
            if PROTECTED in targets or refspec == ":" or "*" in target:
                return "never push to main."
        return None


def main() -> None:
    data = json.load(sys.stdin)
    command = str(data.get("tool_input", {}).get("command", ""))
    guard = Guard(data.get("cwd") or os.getcwd(), data.get("tool_name") == "PowerShell")
    reason = guard.check(command)
    if reason:
        print(f"Blocked: {reason}", file=sys.stderr)
        sys.exit(2)


if __name__ == "__main__":
    main()
