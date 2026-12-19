from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parent.parent

EXPECTED_FILES = {
    "一键安装自启.bat": [
        [
            "未找到完整安装包文件（可能缺少 outputs\\AtkMouseBattery.exe、scripts\\Install-Startup.ps1 或 engine\\runtime\\python.exe）。",
            "• 如从网盘下载：请用网盘客户端下载【完整版本文件夹】并全部解压，切勿只单独下载单个 .bat 文件！",
            "• 如从源码仓库运行：请在根目录的 PowerShell 中依次执行：",
            "  1. 不带参数运行 scripts\\Build.ps1（输出到 outputs\\）",
            "  2. 运行 scripts\\Build-Backend.ps1 -OutputDirectory .\\engine\\runtime",
        ],
        [
            "已安装到固定目录并已尝试启动新版，也可随时从开始菜单打开 MyFinder 设备电量。",
        ],
        [
            "安装失败，请查看上面的错误信息。",
        ],
    ],
    "启动.bat": [
        [
            "未找到完整程序文件（可能缺少 outputs\\AtkMouseBattery.exe 或 engine\\runtime\\python.exe）。",
            "• 如从网盘下载：请用网盘客户端下载【完整版本文件夹】并全部解压，切勿只单独下载单个启动脚本或 .exe！",
            "• 如从源码仓库运行：请在根目录的 PowerShell 中依次执行：",
            "  1. 不带参数运行 scripts\\Build.ps1（输出到 outputs\\）",
            "  2. 运行 scripts\\Build-Backend.ps1 -OutputDirectory .\\engine\\runtime",
        ],
    ],
    "一键卸载自启.bat": [
        [
            "已移除所选的自启快捷方式，程序文件和设置均已保留。",
        ],
        [
            "未找到完整安装包文件（可能缺少 scripts\\Uninstall-Startup.ps1 或 scripts\\Install.Common.ps1）。",
            "• 请在完整解压后的版本文件夹中运行本脚本，切勿只单独下载单个 .bat 文件！",
        ],
        [
            "移除自启失败，请查看上面的错误信息。",
        ],
    ],
}

SET_LINE_RE = re.compile(r'^set "(_MF_L\d+)=(.*)"$')
FORBIDDEN_TOKENS = ("-encodedcommand", "frombase64string", "invoke-expression")
BAD_OUTPUT_MARKERS = (
    "is not recognized",
    "AT command",
    "Invalid command",
    "不是内部或外部命令",
    "Unrecognized escape sequence",
)


def _decode_regex_unescape_strict(value: str, context: str) -> str:
    """Decode only \\\\ and \\uXXXX sequences matching .NET Regex.Unescape safely."""
    chars: list[str] = []
    i = 0
    n = len(value)
    while i < n:
        ch = value[i]
        if ch != "\\":
            chars.append(ch)
            i += 1
            continue
        if i + 1 >= n:
            raise AssertionError(f"{context}: dangling trailing backslash")
        nxt = value[i + 1]
        if nxt == "\\":
            chars.append("\\")
            i += 2
        elif nxt == "u":
            hex_part = value[i + 2 : i + 6]
            if len(hex_part) != 4 or not re.fullmatch(r"[0-9a-fA-F]{4}", hex_part):
                raise AssertionError(f"{context}: invalid \\u escape at index {i}: {value[i:i+6]!r}")
            chars.append(chr(int(hex_part, 16)))
            i += 6
        else:
            raise AssertionError(f"{context}: unescaped backslash sequence \\{nxt} at index {i}")
    return "".join(chars)


def _extract_message_groups(text: str, filename: str) -> list[list[str]]:
    groups: list[list[str]] = []
    current: list[str] = []
    for lineno, line in enumerate(text.splitlines(), start=1):
        match = SET_LINE_RE.match(line)
        if match:
            key, raw_val = match.groups()
            decoded = _decode_regex_unescape_strict(raw_val, f"{filename}:{lineno} ({key})")
            current.append(decoded)
        elif current:
            groups.append(current)
            current = []
    if current:
        groups.append(current)
    return groups


class BatchScriptTests(unittest.TestCase):
    def test_root_batch_files_match_expected_set(self):
        actual = {p.name for p in ROOT.glob("*.bat")}
        self.assertEqual(actual, set(EXPECTED_FILES))

    def test_batch_files_are_pure_ascii_crlf_without_obfuscation(self):
        for name, expected_groups in EXPECTED_FILES.items():
            with self.subTest(batch=name):
                path = ROOT / name
                raw = path.read_bytes()
                self.assertFalse(raw.startswith(b"\xef\xbb\xbf"), f"{name} must not have UTF-8 BOM")
                bad_bytes = [(idx, b) for idx, b in enumerate(raw) if b >= 0x80]
                self.assertEqual(bad_bytes, [], f"{name} contains non-ASCII bytes: {bad_bytes[:10]}")
                # Every LF must be preceded by CR and no lone CR may exist.
                without_crlf = raw.replace(b"\r\n", b"")
                self.assertNotIn(b"\n", without_crlf, f"{name} contains bare LF line endings")
                self.assertNotIn(b"\r", without_crlf, f"{name} contains bare CR line endings")
                text = raw.decode("ascii")
                lowered = text.lower()
                for token in FORBIDDEN_TOKENS:
                    self.assertNotIn(token, lowered, f"{name} must not contain {token}")
                groups = _extract_message_groups(text, name)
                self.assertEqual(groups, expected_groups)

    @unittest.skipUnless(sys.platform == "win32", "Requires Windows cmd.exe")
    def test_missing_files_output_clean_utf8_under_english_and_chinese_codepages(self):
        with tempfile.TemporaryDirectory(prefix="mf-bat-") as tmp_dir:
            base = Path(tmp_dir)
            dirs = [base / "plain", base / "测试 目录"]
            for target_dir in dirs:
                target_dir.mkdir(parents=True, exist_ok=True)
                for name, expected_groups in EXPECTED_FILES.items():
                    dst = target_dir / name
                    shutil.copy2(ROOT / name, dst)
                    expected_lines = (
                        expected_groups[1] if name == "一键卸载自启.bat" else expected_groups[0]
                    )
                    for codepage in (437, 936):
                        with self.subTest(batch=name, dir=target_dir.name, codepage=codepage):
                            cmdline = f'cmd.exe /d /c "chcp {codepage} >nul && call "{dst}""'
                            proc = subprocess.run(
                                cmdline,
                                cwd=str(target_dir),
                                input=b"\r\n",
                                capture_output=True,
                                timeout=30,
                            )
                            self.assertEqual(
                                proc.returncode,
                                1,
                                f"Expected exit code 1, got {proc.returncode}; stdout={proc.stdout!r}; stderr={proc.stderr!r}",
                            )
                            combined = (proc.stdout + proc.stderr).decode("utf-8", errors="replace")
                            self.assertNotIn("\ufffd", combined, f"Replacement character found in output: {combined!r}")
                            for marker in BAD_OUTPUT_MARKERS:
                                self.assertNotIn(marker, combined, f"Unexpected error marker {marker!r} in output: {combined!r}")
                            for line in expected_lines:
                                self.assertIn(line, combined, f"Missing line {line!r} in output: {combined!r}")


if __name__ == "__main__":
    unittest.main()
