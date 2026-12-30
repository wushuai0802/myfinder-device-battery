"""Path contract: every C# source referenced by a release/build PowerShell script must exist.

The 2.x source refactor moved files under scripts/src/**; stale literals such as
'scripts\\UpdateValidation.cs' only fail at release time, so check them offline.
Local-only .ai/release/*.ps1 are covered when present (or via MYFINDER_AI_RELEASE_DIR).
"""
import os
from pathlib import Path
import re
import unittest


ROOT = Path(__file__).resolve().parent.parent
CS_LITERAL = re.compile(r"""['"]([A-Za-z0-9_./\\-]+\.cs)['"]""")
# Bare names are exclusion lists or files generated at build time, not source paths.
GENERATED = {"AssemblyInfo.generated.cs"}


def referenced_sources(script: Path, repo_root: Path):
    """Yield (literal, resolved path) for each path-like .cs literal in a script."""
    text = script.read_text(encoding="utf-8-sig")
    for literal in CS_LITERAL.findall(text):
        norm = literal.replace("\\", "/")
        if "/" not in norm or Path(norm).name in GENERATED:
            continue
        if norm.startswith(("scripts/", "tools/")):
            yield literal, repo_root / norm
        else:
            yield literal, script.parent / norm


def missing_sources(scripts, repo_root: Path):
    return [f"{s.relative_to(repo_root) if s.is_relative_to(repo_root) else s}: {lit}"
            for s in scripts for lit, path in referenced_sources(s, repo_root) if not path.is_file()]


class ReleaseScriptPathTests(unittest.TestCase):
    def test_scripts_ps1_reference_existing_cs_sources(self):
        scripts = sorted((ROOT / "scripts").glob("*.ps1"))
        self.assertTrue(scripts)
        self.assertTrue(any(True for s in scripts for _ in referenced_sources(s, ROOT)))
        self.assertEqual(missing_sources(scripts, ROOT), [])

    def test_ai_release_ps1_reference_existing_cs_sources(self):
        override = os.environ.get("MYFINDER_AI_RELEASE_DIR")
        release_dir = Path(override) if override else ROOT / ".ai" / "release"
        if not release_dir.is_dir():
            self.skipTest("Local-only .ai/release is absent from this checkout")
        scripts = sorted(release_dir.glob("*.ps1"))
        self.assertEqual(missing_sources(scripts, ROOT), [])

    def test_checker_flags_pre_refactor_update_validation_path(self):
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            fake_root = Path(tmp)
            (fake_root / "scripts" / "src" / "Updates").mkdir(parents=True)
            (fake_root / "scripts" / "src" / "Updates" / "UpdateValidation.cs").write_text("//", encoding="utf-8")
            release = fake_root / ".ai" / "release"
            release.mkdir(parents=True)
            stale = release / "Stale.ps1"
            stale.write_text("$p = Join-Path $repoRoot 'scripts\\UpdateValidation.cs'\n", encoding="utf-8")
            fixed = release / "Fixed.ps1"
            fixed.write_text("$p = Join-Path $repoRoot 'scripts\\src\\Updates\\UpdateValidation.cs'\n", encoding="utf-8")
            self.assertEqual(len(missing_sources([stale], fake_root)), 1)
            self.assertEqual(missing_sources([fixed], fake_root), [])


if __name__ == "__main__":
    unittest.main()
