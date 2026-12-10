import importlib.util
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import patch


class SimulatorLibraryPathTests(unittest.TestCase):
    def test_simctl_container_output_is_trimmed_before_building_paths(self):
        script = Path(__file__).resolve().parents[2] / "scripts/prepare-simulator-library.py"
        spec = importlib.util.spec_from_file_location("simulator_library_preparation", script)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        with patch.object(module.subprocess, "run", return_value=SimpleNamespace(stdout="/tmp/fictional-container\n")):
            container = module.run("xcrun", "simctl", "get_app_container", "fictional-simulator", "fictional-app", "data")
        self.assertEqual("/tmp/fictional-container", container)
        self.assertEqual(Path("/tmp/fictional-container/Documents/Libzora"), Path(container) / "Documents" / "Libzora")


if __name__ == "__main__":
    unittest.main()
