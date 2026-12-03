# Third-party notices

## RZeroF1.Minecraft.SeedMap

XMLLauncher consumes the published `RZeroF1.Minecraft.SeedMap` NuGet package.
The package carries the native `rzero_seedmap.dll`, the fixed Cubiomes source
revision and the complete upstream license files. XMLLauncher does not compile
or redistribute a second Cubiomes implementation.

The current package uses Cubiomes by Cubitect, MIT licensed, revision
`e61f90580cbdd883214a8054670dacae655e59c0`. See the package's
`THIRD-PARTY-NOTICES.md` and `licenses/cubiomes/` entries for the authoritative
source and copyright text.

## RZeroF1.Minecraft.Projection

XMLLauncher consumes the published `RZeroF1.Minecraft.Projection` NuGet package.
The package carries the D3D11 Native renderer, projection parser and the
MinecraftRenderer and schematic-editor third-party license and source notices.

## OW2 ASM

The first-window and early-present Java agents each distribute OW2 ASM Core 9.7.1
under the BSD 3-Clause license. Each JAR includes the full notice in
`META-INF/ASM-LICENSE.txt`. The game's version manifest supplies LWJGL.

Use JDK 21.0.13+9 to reproduce the agents. Each script verifies its input JARs.

```text
python Assets/Launch/first-window/build.py <javac> <maven-repository>
python Assets/Launch/early-present/build.py <javac> <maven-repository>
```
