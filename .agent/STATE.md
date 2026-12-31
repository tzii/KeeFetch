# KeeFetch current state

Status:  WORKING
Agent:   tzii

Focus:   Restrict Direct Site requests to the entry URL origin when enabled.
Next:    Check the pull request gates for strict same-origin mode.
Pointer: feat/strict-same-origin
As-of:   2026-12-31 · based on master 1d3c475

Notes:
- Based on the target and redirect changes in #34 and the review workflow in #35.
- The Overview override leaves the selected profile intact. The policy compares URLs only.
- Before release, try the DLL and PLGX separately with a disposable vault and an internal sign-in redirect.
