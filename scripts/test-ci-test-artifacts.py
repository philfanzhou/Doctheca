#!/usr/bin/env python3
"""Regression tests for the generated-declaration allowlist in ci-test-artifacts.py."""
import importlib.util
from pathlib import Path
import unittest

MODULE_PATH = Path(__file__).with_name("ci-test-artifacts.py")
_spec = importlib.util.spec_from_file_location("ci_test_artifacts", MODULE_PATH)
artifacts = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(artifacts)


class UnexpectedDirtyPathsTests(unittest.TestCase):
    def test_clean_tree_has_no_unexpected_paths(self):
        self.assertEqual(artifacts.unexpected_dirty_paths(""), [])

    def test_generated_frontend_declarations_are_ignored(self):
        status = " M frontend/auto-imports.d.ts\n M frontend/components.d.ts\n"
        self.assertEqual(artifacts.unexpected_dirty_paths(status), [])

    def test_first_line_with_stripped_leading_space_is_still_ignored(self):
        # git_output() strips the whole status string, removing the first line's leading space.
        status = "M frontend/components.d.ts\n M frontend/auto-imports.d.ts\n"
        self.assertEqual(artifacts.unexpected_dirty_paths(status), [])
        self.assertEqual(artifacts.unexpected_dirty_paths("M src/Host/Program.cs\n"), ["src/Host/Program.cs"])

    def test_other_tracked_modifications_are_reported(self):
        status = " M src/Host/Program.cs\n M frontend/auto-imports.d.ts\n?? ignored\n"
        self.assertEqual(artifacts.unexpected_dirty_paths(status), ["src/Host/Program.cs"])

    def test_deleted_generated_declaration_is_allowed(self):
        status = " D frontend/components.d.ts\n"
        self.assertEqual(artifacts.unexpected_dirty_paths(status), [])

    def test_similar_or_renamed_paths_are_not_allowed(self):
        status = (" M frontend/auto-imports.d.ts.bak\n"
                  "R  frontend/auto-imports.d.ts -> docs/x.d.ts\n")
        self.assertEqual(artifacts.unexpected_dirty_paths(status),
                         ["frontend/auto-imports.d.ts.bak", "frontend/auto-imports.d.ts -> docs/x.d.ts"])


if __name__ == "__main__":
    unittest.main()
