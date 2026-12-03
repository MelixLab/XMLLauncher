"""Build the XMLLauncher Win32 child backend for LWJGL 3.4.1, Windows x64."""

import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import urllib.request
import zipfile


REVISION = "05c553125f55f863567cf95fe65a0fdae916ff7d"
SOURCE_SHA256 = "aafe8c505b5802a168817b72e855f6f5459854fb39458c698259257348a4db4d"
SOURCE_URL = f"https://codeload.github.com/LWJGL-CI/glfw/zip/{REVISION}"
HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[4]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", type=Path, help="Use a previously downloaded source ZIP")
    parser.add_argument("--cmake", default="cmake", help="Path to CMake for Visual Studio")
    parser.add_argument("--generator", help="Visual Studio generator, e.g. Visual Studio 18 2026")
    args = parser.parse_args()
    work = ROOT / "obj" / "glfw-3.4.1-child-build"
    work.mkdir(parents=True, exist_ok=True)
    archive = args.archive or work / f"{REVISION}.zip"
    if not archive.exists() and not args.archive:
        with urllib.request.urlopen(SOURCE_URL, timeout=90) as response:
            archive.write_bytes(response.read())
    if hashlib.sha256(archive.read_bytes()).hexdigest() != SOURCE_SHA256:
        raise ValueError(f"GLFW source digest mismatch: {archive}")

    with tempfile.TemporaryDirectory(dir=work) as directory:
        stage = Path(directory)
        with zipfile.ZipFile(archive) as upstream:
            upstream.extractall(stage)
        source = stage / f"glfw-{REVISION}"
        env = dict(os.environ, GIT_CEILING_DIRECTORIES=str(stage))
        patch = (HERE / "win32-child.patch").read_text(encoding="utf-8").encode("utf-8")
        subprocess.run(["git", "apply", "--no-index", "-"],
                       input=patch, cwd=source, env=env, check=True)
        build = stage / "build"
        generator = ["-G", args.generator] if args.generator else []
        subprocess.run([args.cmake, "-S", str(source), "-B", str(build), *generator, "-A", "x64",
                        "-DGLFW_LIBRARY_TYPE=SHARED", "-DUSE_MSVC_RUNTIME_LIBRARY_DLL=OFF",
                        "-DGLFW_BUILD_DOCS=OFF", "-DGLFW_BUILD_EXAMPLES=OFF", "-DGLFW_BUILD_TESTS=OFF",
                        "-DGLFW_INSTALL=OFF", "-DCMAKE_SHARED_LINKER_FLAGS=/Brepro"], check=True)
        subprocess.run([args.cmake, "--build", str(build), "--config", "Release", "--target", "glfw"],
                       check=True)
        output = work / "glfw.dll"
        shutil.copyfile(build / "src" / "Release" / "glfw3.dll", output)
    print(f"{hashlib.sha256(output.read_bytes()).hexdigest()}  {output}")


if __name__ == "__main__":
    main()
