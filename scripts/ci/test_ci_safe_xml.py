"""Regression coverage for the XML reader used by CI evidence checks."""

import tempfile
import unittest
from pathlib import Path
from xml.etree import ElementTree as ET

from ci_safe_xml import parse_xml_bytes, parse_xml_file


class SafeXmlTests(unittest.TestCase):
    def test_preserves_namespaces_attributes_text_and_tails(self):
        xml = '<report xmlns="urn:r" xmlns:a="urn:a" a:id="1">A&amp;B<item/>C</report>'
        for source in (xml, xml.encode("utf-8"), xml.encode("utf-16")):
            with self.subTest(source_type=type(source)):
                root = parse_xml_bytes(source)
                self.assertEqual(root.tag, "{urn:r}report")
                self.assertEqual(root.attrib, {"{urn:a}id": "1"})
                self.assertEqual((root.text, root[0].tag, root[0].tail), ("A&B", "{urn:r}item", "C"))

    def test_rejects_document_types_in_memory_and_streamed_files(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "report.xml"
            for encoding in ("utf-8", "utf-16"):
                data = (" " * 65530 + "<!DOCTYPE report><report/>").encode(encoding)
                path.write_bytes(data)
                for reader, value in ((parse_xml_bytes, data), (parse_xml_file, path)):
                    with self.subTest(reader=reader.__name__, encoding=encoding):
                        with self.assertRaisesRegex(ET.ParseError, "document type"):
                            reader(value)

    def test_malformed_xml_preserves_parse_error_location(self):
        with self.assertRaises(ET.ParseError) as caught:
            parse_xml_bytes(b"<report>\n</different>")
        self.assertEqual(caught.exception.position[0], 2)
        self.assertIsInstance(caught.exception.code, int)


if __name__ == "__main__":
    unittest.main()
