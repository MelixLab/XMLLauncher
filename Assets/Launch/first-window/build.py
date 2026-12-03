"""Rebuild with JDK 21.0.13+9 and Python 3.11+. Pass javac and a Maven repository directory."""
import argparse
import hashlib
import os
from pathlib import Path
import subprocess
import tempfile
import zipfile

src = Path(__file__).resolve().parent
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("javac", type=Path)
parser.add_argument("repository", type=Path)
parser.add_argument("--output", type=Path, default=src.parent / "first-window.jar")
args = parser.parse_args()
dependencies = {
    "org/ow2/asm/asm/9.7.1/asm-9.7.1.jar": "8cadd43ac5eb6d09de05faecca38b917a040bb9139c7edeb4cc81c740b713281",
}
jars = []
for artifact, digest in dependencies.items():
    path = args.repository / artifact
    if hashlib.sha256(path.read_bytes()).hexdigest() != digest:
        raise ValueError(f"Dependency checksum mismatch: {artifact}")
    jars.append(path)

with tempfile.TemporaryDirectory() as temp:
    classes = Path(temp)
    subprocess.run([args.javac, "--release", "17", "-g:none", "-encoding", "UTF-8", "-classpath",
                    os.pathsep.join(map(str, jars)), "-d", classes, *sorted(src.glob("*.java"))], check=True)
    files = {
        "META-INF/MANIFEST.MF": b"Manifest-Version: 1.0\r\nPremain-Class: xml.launcher.window.FirstWindowAgent\r\n\r\n",
        "META-INF/ASM-LICENSE.txt": (src / "ASM-LICENSE.txt").read_text(encoding="utf-8").encode(),
    }
    for file in classes.rglob("*.class"):
        prefix = "private/" if file.name.startswith("GlfwTransformer") else ""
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
