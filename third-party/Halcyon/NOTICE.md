# Halcyon libraries (Chattel, Chattel-AssetTools, Halcyon.Whip.Client)

Anaximander uses these as the published NuGet packages Chattel 3.0.0, Chattel-AssetTools 3.0.0 and Halcyon.Whip.Client 2.1.0
(ADR 0062). The packages carry only a nuspec, a README and the DLLs, so the licence and copyright notices that the code in the
DLLs requires are kept here and shipped in the release archive's `dependency-notices/Halcyon/`.

| Package | Licence (nuspec) | Copyright (csproj) |
| --- | --- | --- |
| Chattel 3.0.0 | MIT | Copyright 2015-2026 InWorldz Halcyon developers and Ricky Curtice |
| Chattel-AssetTools 3.0.0 | MIT | Copyright 2015-2026 InWorldz Halcyon developers and Ricky Curtice |
| Halcyon.Whip.Client 2.1.0 | Apache-2.0 | Copyright 2017-2026 InWorldz and Halcyon developers |

Code inside Chattel.dll under other terms: `StratusAsset.cs` is BSD-3-Clause, copyright 2015 InWorldz Halcyon Developers (its notice
must accompany binary redistribution), and `LibLog.cs` is MIT, copyright 2011-2017 Damian Hickey.

| File here | Content |
| --- | --- |
| `Chattel-LICENSE` | `src/Chattel/LICENSE`, MIT, "Copyright (c) 2017 Ricky Curtice" |
| `Halcyon.Whip.Client-LICENSE` | `src/Halcyon.Whip.Client/LICENSE`, Apache License 2.0 |
| `StratusAsset-BSD-3-Clause-header.txt` | the leading comment of `src/Chattel/CloudFilesProvider/StratusAsset.cs` |
| `LibLog-header.txt` | the leading comment of `src/Chattel/LibLog.cs` |
| `source-headers.txt` | the leading comment (MIT terms) of every other `.cs` file under `src/Chattel`, `src/Chattel-AssetTools` and `src/Halcyon.Whip.Client` that has one, each under its path |

Source: the Halcyon repository (`HalcyonGrid/halcyon`) at commit `0689eb6146702f3dfbe4c128abe2ca29f1242ecf`, the commit named by the
nuspec `<repository commit>` of all three packages. The files are byte-exact copies taken read-only with `git show 0689eb6:<path>` (the
header files are the leading comment block of the path named above, with a trailing newline); nothing in the Halcyon repository
was checked out or changed. The Halcyon source at that commit, not the packages, is what these notices were read from: the packages
were not compared with it. A new package version needs these files re-read from its `<repository commit>`.
