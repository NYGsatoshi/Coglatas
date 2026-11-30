"""Read CI manifests and reports without accepting document type declarations."""

from pathlib import Path
from xml.etree import ElementTree as ET
from xml.parsers import expat


def _reject_doctype(name, system_id, public_id, has_internal_subset):
    raise ET.ParseError("XML document type declarations are forbidden")


def _element_name(name: str) -> str:
    # Expat separates the namespace URI and local name. ElementTree uses Clark notation.
    return "{" + name if "}" in name else name


def _parse_xml(chunks) -> ET.Element:
    tree = ET.TreeBuilder()
    parser = expat.ParserCreate(namespace_separator="}")
    parser.buffer_text = True
    parser.StartDoctypeDeclHandler = _reject_doctype

    def start(name, attributes):
        tree.start(_element_name(name), {_element_name(k): v for k, v in attributes.items()})

    parser.StartElementHandler = start
    parser.EndElementHandler = lambda name: tree.end(_element_name(name))
    parser.CharacterDataHandler = tree.data
    try:
        for chunk in chunks:
            parser.Parse(chunk, False)
        parser.Parse(b"", True)
    except expat.ExpatError as exc:
        error = ET.ParseError(str(exc))
        error.code = exc.code
        error.position = (exc.lineno, exc.offset)
        raise error from exc
    return tree.close()


def parse_xml_bytes(data: bytes | str) -> ET.Element:
    return _parse_xml((data,))


def parse_xml_file(path: Path) -> ET.Element:
    with path.open("rb") as source:
        return _parse_xml(iter(lambda: source.read(65536), b""))
