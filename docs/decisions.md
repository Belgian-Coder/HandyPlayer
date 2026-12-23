# Decisions

## A file is followed by its size and time, not by its path (2026-12-23)

What: a row follows its file to another path only when exactly one row and one file have that size and time.
Why: data must never go to the wrong video; hashing every file is too slow on a share. Rejected: a new matcher for all move cases at once.
Look again: when a user reports data on the wrong video, or the move cases need a change.
