"""Tests for guard_git.py. The commands are only parsed, never executed.

Run: uv run --no-project python -I .claude/hooks/test_guard_git.py
"""

import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HOOK = Path(__file__).with_name("guard_git.py")
spec = importlib.util.spec_from_file_location("guard_git", HOOK)
guard_git = importlib.util.module_from_spec(spec)
spec.loader.exec_module(guard_git)

BLOCKED_ON_MAIN = [
    "git commit -m x",
    "git --no-pager commit -m x",
    "git -c user.name=x commit -m x",
    "rtk git commit -m x",
    "GIT_EDITOR=true git commit",
    "git add a.cs && git commit -m x",
    "git status\ngit commit -m x",
    "(git commit -m x)",
    'bash -c "git commit -m x"',
    "git push",
    "git push origin HEAD",
    "git switch -c feat/y; git commit -m x",
    "git switch -c feat/y || git commit -m x",
    "git commit -m \"$(cat <<'EOF'\nfix: don't fail\nEOF\n)\"",
]
ALLOWED_ON_MAIN = [
    "git status",
    "git log --grep commit",
    'echo "never git commit here"',
    "echo git commit",
    "cat > notes.md <<'EOF'\ngit commit -m x\nEOF",
    "git push origin feat/x",
    "git push --tags",
    "git switch -c feat/y && git commit -m x",
    "git checkout -b feat/y 2>&1 && git add a.cs && git commit -m x",
    "git switch -c feat/y && git push -u origin HEAD",
]
BLOCKED_ON_FEATURE = [
    "git push origin main",
    'git push origin "main"',
    "git push origin HEAD:main",
    "git push origin feat/x:refs/heads/main",
    "git push origin +main",
    "git push origin --delete main",
    "git push --all",
    "git push --mirror",
    "git push --force",
    "git push origin feat/x --force",
    "git push origin feat/x --force-with-lease",
    "git push -uf origin feat/x",
    "git push origin +feat/x",
    "git switch main && git commit -m x",
    "git checkout main && git commit -m x",
    "git commit --amend",
    "git commit -m x --no-verify",
]
ALLOWED_ON_FEATURE = [
    "git commit -m x",
    'git commit -m "docs: explain git push origin main && --amend"',
    "git commit -m \"$(cat <<'EOF'\nfix: x\n\ngit push origin main\nEOF\n)\"",
    "git push",
    "git push origin feat/x 2>&1 | tail -5",
    "git push -u origin feat/x",
    "git push origin feat/main",
    "git push origin main:feat/x",
    "git checkout main -- a.cs && git commit -m x",
    "git checkout a.cs && git commit -m x",
]


class GuardTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.temp = tempfile.TemporaryDirectory()
        cls.main = f"{cls.temp.name}/on-main"
        cls.feature = f"{cls.temp.name}/on-feature"
        for path, branch in ((cls.main, "main"), (cls.feature, "feat/x")):
            subprocess.run(["git", "init", "-q", "-b", branch, path], check=True)

    @classmethod
    def tearDownClass(cls) -> None:
        cls.temp.cleanup()

    def verify(self, cwd: str, commands: list[str], blocked: bool, powershell: bool = False) -> None:
        for command in commands:
            with self.subTest(command=command):
                reason = guard_git.Guard(cwd, powershell).check(command)
                self.assertEqual(blocked, reason is not None, reason)

    def test_on_main(self) -> None:
        self.verify(self.main, BLOCKED_ON_MAIN, True)
        self.verify(self.main, ALLOWED_ON_MAIN, False)

    def test_on_feature(self) -> None:
        self.verify(self.feature, BLOCKED_ON_FEATURE, True)
        self.verify(self.feature, ALLOWED_ON_FEATURE, False)

    def test_other_directory(self) -> None:
        into_main = [f'git -C "{Path(self.main).as_posix()}" commit -m x', "cd ../on-main && git commit -m x"]
        self.verify(self.feature, into_main, True)
        self.verify(self.main, ["cd ../on-feature && git commit -m x"], False)

    def test_powershell(self) -> None:
        native = str(Path(self.main))
        blocked = [
            f"Set-Location {native}; git commit -m x",
            f"git -C {native} commit -m x",
            "& git.exe push origin main",
            "git commit -m @'\nfix: don't\n'@; git push origin main",
        ]
        self.verify(self.feature, blocked, True, powershell=True)
        self.verify(self.feature, ["git commit -m @'\nfix: don't\n'@"], False, powershell=True)

    def test_exit_codes(self) -> None:
        for command, expected in (("git commit -m x", 2), ("git status", 0)):
            data = json.dumps({"tool_name": "Bash", "cwd": self.main, "tool_input": {"command": command}})
            result = subprocess.run([sys.executable, "-I", str(HOOK)], input=data, text=True, capture_output=True)
            self.assertEqual(expected, result.returncode, result.stderr)


if __name__ == "__main__":
    unittest.main()
