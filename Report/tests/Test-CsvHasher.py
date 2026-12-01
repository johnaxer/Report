"""End-to-end checks. Run: python Report/tests/Test-CsvHasher.py"""
import base64
import csv
import hashlib
import io
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import unittest

TOOLS = Path(__file__).resolve().parents[1] / "tools"
PROJECT = TOOLS / "CsvHasher" / "CsvHasher.csproj"
PUBLISH = TOOLS.parents[1] / "Publish" / "Tools" / "CsvHasher"
EXECUTABLE = PUBLISH / "CsvHasher.exe"


def run(command):
    return subprocess.run(command, capture_output=True, encoding="utf-8", errors="replace", timeout=180)


class CsvHasherChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        result = run(["dotnet", "publish", str(PROJECT), "-c", "Release", "--nologo", "-v", "quiet"])
        if result.returncode:
            raise RuntimeError(result.stdout + result.stderr)

    def setUp(self):
        self.folder = tempfile.TemporaryDirectory(prefix="csvhasher-")
        self.addCleanup(self.folder.cleanup)
        self.source = Path(self.folder.name) / "input data.csv"
        self.output = self.source.with_name("input data.hashed.csv")

    def write(self, text):
        self.source.write_text(text, encoding="utf-8-sig", newline="")

    def convert(self, column="Secret"):
        return run([str(EXECUTABLE), str(self.source), column])

    def assert_rejected(self, result):
        self.assertNotEqual(result.returncode, 0, result.stdout)
        self.assertFalse(self.output.exists())
        self.assertFalse(list(self.source.parent.glob(".csvhash-*.tmp")))

    def test_round_trip_and_identity_v3_hashes(self):
        rows = [["Label", "Secret", "備註"],
                ["1", "001234", '逗號,引號"及\r\n換行'],
                ["2", "", "empty"], ["3", " \t\u3000", "whitespace"],
                ["4", "  中文密碼  ", "keep spaces"],
                ["5", "001234", "same password"], ["6", 'a,"b\nc', "special"]]
        buffer = io.StringIO(newline="")
        csv.writer(buffer).writerows(rows)
        self.write(buffer.getvalue())
        original = self.source.read_bytes()
        result = self.convert("sEcReT")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Hashed: 4; skipped: 2", result.stdout)
        self.assertIn("header excluded): 2, 3", result.stdout)
        self.assertEqual(original, self.source.read_bytes())
        self.assertTrue(self.output.read_bytes().startswith(b"\xef\xbb\xbf"))
        with self.output.open(encoding="utf-8-sig", newline="") as stream:
            actual = list(csv.reader(stream))
        self.assertEqual(actual[0], rows[0] + ["hash_txt"])
        for source, converted in zip(rows[1:], actual[1:]):
            self.assertEqual(converted[:-1], source)
            if not source[1].strip():
                self.assertEqual(converted[-1], "")
                continue
            # Independently decode the official Identity V3 wire format and verify PBKDF2.
            data = base64.b64decode(converted[-1], validate=True)
            self.assertEqual(data[0], 1)
            prf, iterations, salt_size = struct.unpack(">III", data[1:13])
            self.assertEqual(prf, 2)  # HMAC-SHA512
            self.assertGreaterEqual(iterations, 100000)
            salt, key = data[13:13 + salt_size], data[13 + salt_size:]
            self.assertEqual(hashlib.pbkdf2_hmac("sha512", source[1].encode(), salt, iterations, len(key)), key)
        self.assertNotEqual(actual[1][-1], actual[5][-1])

    def test_bad_inputs_leave_no_output(self):
        cases = ["A,B\nx,y\n", "Secret,SECRET\nx,y\n", "Secret,hash_TXT\nx,y\n",
                 "Secret,\nx,y\n", 'Secret\n"unclosed', 'Secret\na"b\n',
                 'Secret\n"abc"x\n', "Secret,B\nx\n", "Secret\nx,y\n", ""]
        for text in cases:
            with self.subTest(text=text):
                self.write(text)
                self.assert_rejected(self.convert())
        self.source.write_bytes(b"Secret\r\npassword\r\n")
        self.assert_rejected(self.convert())
        self.source.write_bytes(b"\xef\xbb\xbfSecret\r\n\xff")
        self.assert_rejected(self.convert())

    def test_header_only(self):
        self.write("Secret\r\n")
        result = self.convert()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Hashed: 0; skipped: 0", result.stdout)
        self.assertIn("Completed: 100% | 0/0", result.stderr)

    def test_progress_is_reported_before_completion(self):
        import queue
        import threading

        self.write("Secret\r\n" + "progress-test-password\r\n" * 100)
        with subprocess.Popen([str(EXECUTABLE), str(self.source), "Secret"],
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                              encoding="utf-8", errors="replace") as process:
            messages = queue.Queue()
            lines = []

            def read_messages():
                for line in process.stderr:
                    lines.append(line)
                    if "rows/s" in line and "| 0/100 |" not in line:
                        messages.put(line)

            reader = threading.Thread(target=read_messages, daemon=True)
            reader.start()
            try:
                progress = messages.get(timeout=30)
                self.assertRegex(progress, r"Progress: \d+\.\d% \| [1-9]\d*/100")
                self.assertFalse(self.output.exists())
                process.wait(timeout=60)
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait()
                reader.join(timeout=5)
            stdout = process.stdout.read()
        stderr = "".join(lines)
        self.assertEqual(process.returncode, 0, stderr)
        self.assertIn("Finalizing output...", stderr)
        self.assertIn("Completed: 100% | 100/100", stderr)
        self.assertIn("total elapsed:", stderr)
        self.assertIn("ETA:", progress)
        self.assertNotIn("progress-test-password", stderr + stdout)
        self.assertTrue(self.output.exists())

    def test_existing_output_is_preserved(self):
        self.write("Secret\r\nabc\r\n")
        self.output.write_bytes(b"existing output")
        self.assertNotEqual(self.convert().returncode, 0)
        self.assertEqual(self.output.read_bytes(), b"existing output")

    def test_executable_entry_point(self):
        command = [str(EXECUTABLE)]
        result = run(command)
        self.assertEqual(result.returncode, 0)
        self.assertIn("Usage:", result.stdout)
        self.assertEqual(run(command + ["--help"]).returncode, 0)
        self.assertNotEqual(run(command + ["a", "b", "c"]).returncode, 0)
        self.assertNotEqual(run(command + ["", "Secret"]).returncode, 0)
        self.assertNotEqual(run(command + [str(self.source)]).returncode, 0)
        self.assert_rejected(run(command + [str(self.source), "Secret"]))
        self.write('"初始 密碼",Other\r\n00123,kept\r\n')
        result = run(command + [str(self.source), "初始 密碼"])
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertTrue(self.output.exists())


    def test_non_csv_extension(self):
        self.write("Secret\r\nabc\r\n")
        other = self.source.with_suffix(".txt")
        self.source.rename(other)
        self.assert_rejected(run([str(EXECUTABLE), str(other), "Secret"]))

    def test_single_file_runs_in_isolation(self):
        self.assertEqual([p.name for p in PUBLISH.iterdir()], ["CsvHasher.exe"])
        isolated = self.source.parent / "isolated"
        isolated.mkdir()
        executable = isolated / "CsvHasher.exe"
        shutil.copy2(EXECUTABLE, executable)
        self.write("Secret\r\nstandalone\r\n")
        env = os.environ.copy()
        env["PATH"] = ""
        for key in list(env):
            if key.upper().startswith("DOTNET_ROOT"):
                del env[key]
        env["DOTNET_ROOT"] = str(isolated / "no-installed-runtime")
        env["DOTNET_ROOT_X64"] = env["DOTNET_ROOT"]
        env["DOTNET_MULTILEVEL_LOOKUP"] = "0"
        env["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(isolated / "extracted")
        env["DOTNET_HOST_TRACE"] = "1"
        env["DOTNET_HOST_TRACEFILE"] = str(isolated / "host-trace.txt")
        result = subprocess.run([str(executable), str(self.source), "Secret"],
                                cwd=isolated, env=env, capture_output=True,
                                encoding="utf-8", errors="replace", timeout=60)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertTrue(self.output.exists())
        trace = (isolated / "host-trace.txt").read_text(encoding="utf-8")
        self.assertIn("Detected Single-File app bundle", trace)
        self.assertIn("Executing as a self-contained app", trace)
        self.assertIn("Using internal fxr", trace)
        self.assertIn("Using internal hostpolicy", trace)


if __name__ == "__main__":
    unittest.main(verbosity=2)
