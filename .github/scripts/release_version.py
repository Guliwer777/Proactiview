"""Export the public version and the build number for a Proactiview tag."""

import os
import re
import sys
from pathlib import Path


tag = sys.argv[1]
match = re.fullmatch(r"v(\d{1,6}\.\d{1,6}(?:\.\d{1,6})?)(?:\.([1-9]\d{0,4}))?", tag)
if not match or (match[2] and match[1].count(".") != 2):
    raise SystemExit(f"Invalid release tag: {tag}")
version, build = match[1], int(match[2] or 1)
if build > 65534:
    raise SystemExit("Build number exceeds the Windows assembly limit.")
windows = version if version.count(".") == 2 else version + ".0"
with Path(os.environ["GITHUB_ENV"]).open("a", encoding="utf-8") as env:
    print(f"RELEASE_VERSION={version}", file=env)
    print(f"RELEASE_BUILD={build}", file=env)
    print(f"WINDOWS_VERSION={windows}.{build}", file=env)
    print(f"RELEASE_TITLE=Proactiview {version} build {build}", file=env)
