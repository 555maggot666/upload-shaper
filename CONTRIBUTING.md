# Contributing

## Report a bug

Open an issue with the bug report form. It asks for your versions, your
setup and the steps that lead to the problem.

Issues are public. Remove user names, device names, titles, IDs, host names,
IP addresses and tokens from everything you paste.

## Pull requests

- Keep them small: one change per pull request.
- Add or adjust tests for changed behavior.
- Update the documentation if behavior, settings or the API change.

Run these checks before you open the pull request:

```
dotnet build -c Release -warnaserror
dotnet test -c Release --no-build
python3 scripts/test_update_manifest.py
python3 scripts/test_check_links.py
python3 scripts/check-links.py
```

See [development](docs/development.md) for the setup, the UI harness and the
release steps.
