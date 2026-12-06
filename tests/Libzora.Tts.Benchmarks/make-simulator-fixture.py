#!/usr/bin/env python3
"""Create an explicitly synthetic EPUB for the offline simulator TTS timing check."""
import argparse
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--output", type=Path, required=True, help="New EPUB file")
args = parser.parse_args()
if args.output.exists():
    parser.error("The output must not already exist")
args.output.parent.mkdir(parents=True, exist_ok=True)
# Each sentence is longer than half the merge target, retaining ten distinct
# playback segments while exercising the normal EPUB reader/import pipeline.
body = "".join(f"<p>{i:02d}" + chr(ord("甲") + i) * 178 + "。</p>" for i in range(10))
with ZipFile(args.output, "w") as archive:
    archive.writestr("mimetype", "application/epub+zip")
    archive.writestr("META-INF/container.xml", '<?xml version="1.0"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="content.opf" media-type="application/oebps-package+xml"/></rootfiles></container>', compress_type=ZIP_DEFLATED)
    archive.writestr("content.opf", '<?xml version="1.0"?><package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="id"><metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:identifier id="id">urn:libzora:synthetic-tts-timing-fixture</dc:identifier><dc:title>TTS Timing Fixture</dc:title><dc:language>zh</dc:language><dc:creator>Synthetic Test Fixture</dc:creator><meta property="dcterms:modified">2026-12-06T00:00:00Z</meta></metadata><manifest><item id="body" href="body.xhtml" media-type="application/xhtml+xml"/><item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/></manifest><spine><itemref idref="body"/></spine></package>', compress_type=ZIP_DEFLATED)
    archive.writestr("body.xhtml", '<?xml version="1.0"?><html xmlns="http://www.w3.org/1999/xhtml"><head><title>Offline Timing Fixture</title></head><body>' + body + '</body></html>', compress_type=ZIP_DEFLATED)
    archive.writestr("nav.xhtml", '<?xml version="1.0"?><html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops"><head><title>Navigation</title></head><body><nav epub:type="toc"><ol><li><a href="body.xhtml">Offline Timing Fixture</a></li></ol></nav></body></html>', compress_type=ZIP_DEFLATED)
print("Created synthetic ten-sentence timing fixture")
