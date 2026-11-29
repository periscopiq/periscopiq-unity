#!/usr/bin/env python3
import re
import sys
from pathlib import Path


FORBIDDEN = {
    "Unity/player storage": r"\bPlayerPrefs\b|\bpersistentDataPath\b",
    "file or directory storage": (
        r"\b(?:System\.IO\.)?(?:FileStream|Directory)\b|"
        r"\bFile\.(?:Read|Write|Open|Create|Delete|Append|Move|Copy)"
    ),
    "browser or key-value storage": (
        r"\b(?:localStorage|sessionStorage|IndexedDB|AsyncStorage|"
        r"SharedPreferences|NSUserDefaults|UserDefaults|Keychain)\b"
    ),
    "cookies": r"\bCookie(?:Container|Collection)?\b|document\.cookie",
    "device or advertising identifiers": (
        r"\b(?:deviceUniqueIdentifier|identifierForVendor|advertisingIdentifier|"
        r"ANDROID_ID|GAID|IDFA|IDFV|IMEI|UDID)\b"
    ),
    "IP address or network identity": (
        r"\bIPAddress\b|\bNetworkInterface\b|"
        r"\bDns\.(?:GetHost|GetHostAddresses)|"
        r"cf-connecting-ip|x-forwarded-for|REMOTE_ADDR"
    ),
}


def violations(text):
    return [
        label
        for label, expression in FORBIDDEN.items()
        if re.search(expression, text, re.IGNORECASE)
    ]


def main():
    if len(sys.argv) == 2 and sys.argv[1] == "--self-test":
        fixtures = (
            "PlayerPrefs.SetString",
            "Application.persistentDataPath",
            "System.IO.File.WriteAllText",
            "window.localStorage",
            "SharedPreferences",
            "document.cookie",
            "deviceUniqueIdentifier",
            "advertisingIdentifier",
            "IPAddress",
            "X-Forwarded-For",
        )
        for fixture in fixtures:
            if not violations(fixture):
                print("storage-free guard self-test failed", file=sys.stderr)
                return 1
        print("storage-free guard self-test passed")
        return 0

    root = Path(__file__).resolve().parent.parent
    sources = [
        source
        for directory in (root / "Runtime", root / "Samples~")
        for source in directory.rglob("*.cs")
    ]
    failed = False
    for source in sources:
        for line_number, line in enumerate(source.read_text(encoding="utf-8").splitlines(), 1):
            for label in violations(line):
                print(f"{source.relative_to(root)}:{line_number}: prohibited {label}", file=sys.stderr)
                failed = True
    if failed:
        return 1
    print(f"storage-free guard passed ({len(sources)} source files)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
