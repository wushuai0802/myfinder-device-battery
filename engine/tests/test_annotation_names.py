"""Every name used inside a type annotation in engine/ must resolve.

PEP 563 (``from __future__ import annotations``) keeps annotations as strings, so
a missing typing import (e.g. ``Dict`` in providers/corsair.py) loads and runs
fine until a type-hint consumer (IDE, pyflakes/F821, typing.get_type_hints on
evaluated code) trips over it. This static scan keeps those annotations honest
without importing every provider and without touching HID.
"""
from __future__ import annotations

import ast
import builtins
import sys
import unittest
from pathlib import Path

ENGINE_DIR = Path(__file__).resolve().parents[1]
for candidate in (ENGINE_DIR, ENGINE_DIR / "tests"):
    if str(candidate) not in sys.path:
        sys.path.insert(0, str(candidate))

import _hidstub  # noqa: E402, F401

BUILTINS = frozenset(dir(builtins))


def _bound_names(tree: ast.AST) -> set[str]:
    """Lenient module-wide binding set: imports, defs, args and every stored name."""
    names: set[str] = set()
    for node in ast.walk(tree):
        if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef, ast.ClassDef)):
            names.add(node.name)
        elif isinstance(node, ast.arg):
            names.add(node.arg)
        elif isinstance(node, ast.Import):
            for alias in node.names:
                names.add((alias.asname or alias.name).split(".")[0])
        elif isinstance(node, ast.ImportFrom):
            for alias in node.names:
                if alias.name != "*":
                    names.add(alias.asname or alias.name)
        elif isinstance(node, ast.Name) and isinstance(node.ctx, (ast.Store, ast.Del)):
            names.add(node.id)
        elif isinstance(node, ast.ExceptHandler) and node.name:
            names.add(node.name)
    return names


def _annotation_expressions(tree: ast.AST):
    for node in ast.walk(tree):
        for attribute in ("annotation", "returns"):
            annotation = getattr(node, attribute, None)
            if isinstance(annotation, ast.expr):
                yield annotation


def _undefined_annotation_names(path: Path) -> list[tuple[int, str]]:
    tree = ast.parse(path.read_text(encoding="utf-8-sig"), filename=str(path))
    bound = _bound_names(tree) | BUILTINS
    missing = []
    for annotation in _annotation_expressions(tree):
        for node in ast.walk(annotation):
            if isinstance(node, ast.Name) and node.id not in bound:
                missing.append((node.lineno, node.id))
    return missing


class AnnotationNameTests(unittest.TestCase):
    def test_engine_annotation_names_all_resolve(self):
        problems = []
        sources = sorted(
            path for path in ENGINE_DIR.rglob("*.py")
            if "tests" not in path.relative_to(ENGINE_DIR).parts
        )
        self.assertTrue(sources, "no engine sources found")
        for path in sources:
            for line, name in _undefined_annotation_names(path):
                problems.append(f"{path.relative_to(ENGINE_DIR)}:{line}: undefined annotation name '{name}'")
        self.assertEqual(problems, [], "\n".join(problems))

    def test_corsair_typing_names_are_imported(self):
        # Regression for providers/corsair.py:624 (`found: Dict[...] = {}`): the
        # module imported List/Optional/Tuple but not Dict.
        from providers import corsair  # noqa: F401  (import must stay side-effect free)

        source = (ENGINE_DIR / "providers" / "corsair.py").read_text(encoding="utf-8-sig")
        tree = ast.parse(source)
        imported = set()
        for node in ast.walk(tree):
            if isinstance(node, ast.ImportFrom) and node.module == "typing":
                imported.update(alias.name for alias in node.names)
        used = {node.id for node in ast.walk(tree)
                if isinstance(node, ast.Name) and node.id}
        # Names referenced by corsair annotations that come from typing.
        typing_names = {"Dict", "List", "Optional", "Tuple", "Sequence", "Iterable"}
        for missing in sorted((used & typing_names) - imported):
            self.fail(f"providers/corsair.py uses typing.{missing} without importing it")


if __name__ == "__main__":
    unittest.main()
