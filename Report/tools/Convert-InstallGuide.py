"""Convert the installation Markdown to an A4 PDF (markdown, PyMuPDF required)."""
import argparse
import os
import re
import xml.etree.ElementTree as ET
from pathlib import Path

import fitz
import markdown


def convert(source: Path, destination: Path):
    text = source.read_text(encoding="utf-8-sig")
    text = re.sub(r"\*\*\r?\n(?=\*\*By )", "**  \n", text)
    # HackMD admonitions must also remain readable outside HackMD.
    text = re.sub(r"^:::(?:danger|warning|success|info)\s*$", "> **注意**", text, flags=re.M)
    text = re.sub(r"^:::\s*$", "", text, flags=re.M)
    body = markdown.markdown(text, extensions=["tables", "pymdownx.superfences", "sane_lists"])
    # Story doesn't retain HTML ol start values; make the step numbers explicit.
    tree = ET.fromstring("<div>" + body + "</div>")
    for element in list(tree):
        title = "".join(element.itertext())
        if (element.tag == "h2" and title.startswith(("三", "四", "五"))) or (
            element.tag == "h3" and any(part in title for part in ["準備資料", "建立群組查詢", "啟動與驗證"])
        ) or (element.tag == "p" and title.startswith("當 ") and "ConfigureGoogle" in title):
            element.set("style", "page-break-before: always;")
    for element in tree.iter():
        if element.tag == "table":
            element.set("cellspacing", "0")
        if element.tag in {"h1", "h2", "h3", "pre", "table"}:
            element.set("style", element.get("style", "") + "page-break-inside: avoid;")
    for ordered in tree.iter("ol"):
        number = int(ordered.get("start", "1"))
        ordered.tag = "div"
        for item in ordered:
            if item.tag == "li":
                item.tag = "p"
                item.text = f"{number}. " + (item.text or "")
                number += 1
    body = ET.tostring(tree, encoding="unicode", method="html")
    css = """
    @font-face { font-family: Guide; src: url(msjh.ttf); }
    @font-face { font-family: Guide; src: url(msjhbd.ttf); font-weight: bold; }
    body { font-family: Guide, sans-serif; font-size: 11pt; line-height: 1.6; color: #283342; }
    h1 { font-size: 24pt; color: #183852; margin-bottom: 18pt; }
    h2 { font-size: 17pt; color: #183852; margin-top: 22pt; margin-bottom: 12pt; page-break-after: avoid; }
    h3 { font-size: 13pt; color: #183852; margin-top: 16pt; margin-bottom: 9pt; page-break-after: avoid; }
    p { margin: 7pt 0; }
    li { margin: 6pt 0; }
    table { border-collapse: collapse; border-spacing: 0; width: 100%; margin: 10pt 0; font-size: 10pt; }
    th { color: #183852; font-weight: bold; }
    th, td { border: 0.5pt solid #bdcbd5; padding: 7pt; vertical-align: top; }
    pre { border-left: 2pt solid #bdcbd5; padding: 10pt; font-size: 10pt; white-space: pre-wrap; }
    code { font-family: Guide, sans-serif; font-size: 10pt; }
    blockquote { border-left: 3pt solid #8babc0; padding-left: 12pt; margin: 12pt 0; }
    a { color: #176197; }
    """
    fonts = Path(os.environ.get("WINDIR", "C:/Windows")) / "Fonts"
    regular = next((name for name in ["msjh.ttf", "msjh.ttc"] if (fonts / name).is_file()), None)
    bold = next((name for name in ["msjhbd.ttf", "msjhbd.ttc"] if (fonts / name).is_file()), None)
    if not regular or not bold:
        raise RuntimeError("PDF generation requires Microsoft JhengHei regular and bold fonts in Windows Fonts.")
    css = css.replace("url(msjh.ttf)", f"url({regular})").replace("url(msjhbd.ttf)", f"url({bold})")
    story = fitz.Story(html=body, user_css=css, archive=fitz.Archive(str(fonts)))
    page_size = fitz.paper_rect("a4")
    def rectangles(number, filled):
        return page_size, fitz.Rect(44, 42, page_size.width - 44, page_size.height - 44), None
    doc = story.write_with_links(rectangles)
    for index, page in enumerate(doc):
        page.insert_text((40, page.rect.height - 23), f"{index + 1} / {len(doc)}", fontsize=8, color=(0.4, 0.45, 0.5))
    doc.set_metadata({"title": source.stem, "subject": "IIS installation guide", "creator": "Convert-InstallGuide.py"})
    destination.parent.mkdir(parents=True, exist_ok=True)
    doc.save(destination, garbage=4, deflate=True)
    print(f"PDF generated: {len(doc)} pages")
    doc.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    convert(args.source, args.destination)
