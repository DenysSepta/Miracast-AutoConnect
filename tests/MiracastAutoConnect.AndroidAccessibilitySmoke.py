"""Check that the Android companion both permits and requests key filtering."""

from pathlib import Path
import xml.etree.ElementTree as ET
import unittest


ROOT = Path(__file__).resolve().parents[1]
ANDROID = "{http://schemas.android.com/apk/res/android}"


class AccessibilityMetadataTests(unittest.TestCase):
    def test_remote_button_service_requests_key_filtering(self):
        main = ROOT / "android-companion/app/src/main"
        manifest = ET.parse(main / "AndroidManifest.xml")
        services = [item for item in manifest.findall("./application/service")
                    if item.get(ANDROID + "name") == ".RemoteButtonService"]
        self.assertEqual(len(services), 1)
        service = services[0]
        self.assertEqual(service.get(ANDROID + "permission"),
                         "android.permission.BIND_ACCESSIBILITY_SERVICE")
        metadata = [item for item in service.findall("meta-data")
                    if item.get(ANDROID + "name") == "android.accessibilityservice"]
        self.assertEqual(len(metadata), 1)
        resource = metadata[0].get(ANDROID + "resource")
        self.assertEqual(resource, "@xml/accessibility_service_config")
        config = ET.parse(main / "res" / (resource[1:] + ".xml")).getroot()
        self.assertEqual(config.get(ANDROID + "canRequestFilterKeyEvents"), "true")
        flags = config.get(ANDROID + "accessibilityFlags", "").split("|")
        self.assertIn("flagRequestFilterKeyEvents", [flag.strip() for flag in flags])


if __name__ == "__main__":
    unittest.main(verbosity=2)
