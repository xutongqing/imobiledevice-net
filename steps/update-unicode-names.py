"""Regenerate the CLI's embedded Unicode character names for Python string literals."""
import gzip
import hashlib
import io
from pathlib import Path
from urllib.request import urlopen

ROOT = Path(__file__).resolve().parents[1]
BASE = "https://www.unicode.org/Public/17.0.0/ucd/"
SOURCES = {
    "extracted/DerivedName.txt": "019758bbe6c756c40fca6d505187ea660c5e195533e2ff2c841963a212c9d369",
    "NameAliases.txt": "793f6f1e4d15fd90f05ae66460191dc4d75d1fea90136a25f30dd6a4cb950eac",
}


def main():
    buffer = io.BytesIO()
    with gzip.GzipFile(fileobj=buffer, mode="wb", mtime=0) as archive:
        for path, digest in SOURCES.items():
            with urlopen(BASE + path, timeout=30) as response:
                data = response.read()
            if hashlib.sha256(data).hexdigest() != digest:
                raise ValueError(f"Unexpected checksum for {path}")
            for line in data.decode("utf-8").splitlines():
                line = line.partition("#")[0].strip()
                if line:
                    code, name, *_ = (part.strip() for part in line.split(";"))
                    archive.write(f"{code};{name}\n".encode("ascii"))
    (ROOT / "iMobileDevice.Tools/Data/UnicodeNames.gz").write_bytes(buffer.getvalue())


if __name__ == "__main__":
    main()
