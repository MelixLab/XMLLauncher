"""Rebuild with OpenJDK 21.0.13+9. Arguments: javac, local Maven repository, optional output JAR."""
import argparse
import hashlib
import os
from pathlib import Path
import subprocess
import tempfile
import zipfile

source = Path(__file__).resolve().parent
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("javac", type=Path)
parser.add_argument("repository", type=Path)
parser.add_argument("--output", type=Path, default=source.parent / "early-present.jar")
args = parser.parse_args()
artifacts = {
    "org/ow2/asm/asm/9.7.1/asm-9.7.1.jar": "8cadd43ac5eb6d09de05faecca38b917a040bb9139c7edeb4cc81c740b713281",
    "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3.jar": "dc9c7b2d48e8396d68895f8902ffa01e46253de44dfe927533ff09457ebfeec4",
    "org/lwjgl/lwjgl-opengl/3.3.3/lwjgl-opengl-3.3.3.jar": "5062da750e5f7ec89e27e8b67b7d40fa8c4b16890159e35f828116ce6c8eca1e",
}
jars = []
for name, expected in artifacts.items():
    jar = args.repository / name
    if hashlib.sha256(jar.read_bytes()).hexdigest() != expected:
        raise ValueError(f"Dependency checksum mismatch: {name}")
    jars.append(jar)

with tempfile.TemporaryDirectory() as temp:
    classes = Path(temp)
    subprocess.run([args.javac, "--release", "17", "-g:none", "-encoding", "UTF-8", "-classpath",
                    os.pathsep.join(map(str, jars)), "-d", classes, *sorted(source.glob("*.java"))], check=True)
    files = {
        "META-INF/MANIFEST.MF": b"Manifest-Version: 1.0\r\nPremain-Class: xml.launcher.early.EarlyAgent\r\n\r\n",
        "META-INF/ASM-LICENSE.txt": (source.parent / "first-window" / "ASM-LICENSE.txt").read_text(encoding="utf-8").encode(),
    }
    for file in classes.rglob("*.class"):
        prefix = "" if file.name == "EarlyAgent.class" else "private/"
        files[prefix + file.relative_to(classes).as_posix()] = file.read_bytes()
    with zipfile.ZipFile(jars[0]) as asm:
        for name in asm.namelist():
            if name.startswith("org/objectweb/asm/") and name.endswith(".class"):
                files["private/" + name] = asm.read(name)
    with zipfile.ZipFile(args.output, "w") as archive:
        for name, data in sorted(files.items()):
            entry = zipfile.ZipInfo(name, (1980, 1, 1, 0, 0, 0))
            entry.create_system = 0
            entry.external_attr = 0x20
            archive.writestr(entry, data)
print(hashlib.sha256(args.output.read_bytes()).hexdigest(), args.output)
