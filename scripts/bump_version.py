"""Sets the extension's version in the VSIX manifest and in AssemblyInfo.cs.

Run this before building a release:

    python scripts/bump_version.py          # increase the last number: 0.1.3 -> 0.1.4
    python scripts/bump_version.py 0.2.0    # set a specific version

The new version must be higher than the manifest's version, because Visual Studio only offers
an upgrade when that number increases. Exits with an error, leaving both files unchanged, when
the version is not acceptable or a file does not hold the expected version text.
"""

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
MANIFEST = ROOT / "src/AigentStudio/source.extension.vsixmanifest"
ASSEMBLY_INFO = ROOT / "src/AigentStudio/Properties/AssemblyInfo.cs"

# Each pattern captures the text around a version number, so only the number is replaced.
MANIFEST_PATTERN = r'(<Identity\b[^>]*?\bVersion=")([\d.]+)(")'
ASSEMBLY_PATTERN = r'(\[assembly: Assembly(?:File)?Version\(")([\d.]+)("\)\])'


def parse(version):
    """Converts a "major.minor.patch" string to a tuple of integers that compares in version order.

    Exits with an error message for any other format.
    """
    if not re.fullmatch(r"\d+\.\d+\.\d+", version):
        sys.exit(f"'{version}' is not a version of the form major.minor.patch, such as 0.1.4.")
    return tuple(int(part) for part in version.split("."))


def replace_version(path, pattern, version, expected):
    """Returns the content of a file with every version matched by the pattern set to a new one.

    Does not write the file. Exits with an error unless the pattern matches exactly `expected` times.
    Line endings and encoding are preserved.
    """
    text = path.read_bytes().decode("utf-8")
    text, count = re.subn(pattern, rf"\g<1>{version}\g<3>", text)

    if count != expected:
        sys.exit(f"Expected {expected} version number(s) in {path}, found {count}.")
    return text


def main(arguments):
    """Updates both version files from the command line arguments and prints the old and new versions."""
    if len(arguments) > 1:
        sys.exit("Usage: python scripts/bump_version.py [major.minor.patch]")

    # The manifest holds the current version.
    match = re.search(MANIFEST_PATTERN, MANIFEST.read_bytes().decode("utf-8"))
    if not match:
        sys.exit(f"No version found in {MANIFEST}.")
    current = match.group(2)

    # Use the requested version, or increase the patch number of the current one.
    if arguments:
        new = arguments[0]
    else:
        major, minor, patch = parse(current)
        new = f"{major}.{minor}.{patch + 1}"

    if parse(new) <= parse(current):
        sys.exit(f"The new version {new} must be higher than the current version {current}.")

    # Prepare both files before writing, so that an error leaves neither one changed.
    # The assembly versions have a fourth number, which is always zero.
    manifest = replace_version(MANIFEST, MANIFEST_PATTERN, new, 1)
    assembly = replace_version(ASSEMBLY_INFO, ASSEMBLY_PATTERN, f"{new}.0", 2)

    MANIFEST.write_bytes(manifest.encode("utf-8"))
    ASSEMBLY_INFO.write_bytes(assembly.encode("utf-8"))

    print(f"Version changed from {current} to {new}.")


if __name__ == "__main__":
    main(sys.argv[1:])
