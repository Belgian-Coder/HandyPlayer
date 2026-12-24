# B24: files that swap or take each other's path

The user can: swap or rename videos, with or without their scripts, and keep each video's place, history, pairing and offset.
Not included: files that are identical copies, or edited and renamed at once.

A file is its kind, size and modified time. A video row follows its content. A script row moves only together with a
video that is paired with it, to the same name as that video, so a script that was only replaced keeps applying at its path.

| Case between two scans | Video row | Its script row |
|---|---|---|
| Two videos swap names, scripts untouched | follows | stays |
| Videos and their scripts swap names | follows | follows |
| Video and script renamed, new files take the names | follows | follows |
| Script replaced, old one kept under another name, video untouched | stays | stays |
| An unrelated script changed, or its folder is away | follows | stays |
| Chain of renames (b to c, a to b) with scripts | follows | follows |
| A moving video's script is elsewhere but cannot follow (copy, or another name such as a backup) | stays | stays |
| Script edited in place while its video moves | follows | stays at its path |
| An old missing row has the same content as a present one | the present one follows | the same |
| Two present files or rows with the same content | stays | stays |

How we check: one test per row in `FileIdentityTests`.

Steps: [x] table, [x] code and tests, [ ] release.

Status: built, not released.
