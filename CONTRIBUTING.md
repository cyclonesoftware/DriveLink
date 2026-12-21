# Contributing to DriveLink

Bug reports, feature requests and pull requests are welcome.

## Issues

Before you open an issue, search the existing ones. For bugs, include the DriveLink
version (Help → About), the Windows and WinFsp versions, what you expected and what
happened. Report security problems privately, as described in [SECURITY.md](SECURITY.md).

## Pull requests

1. Keep each pull request to one change, and explain why it is needed.
2. Build with the .NET SDK pinned in `global.json` (see [README.md](README.md#build-from-source)).
3. Run `scripts\check.ps1` and the tests under `tests/`. Say in the pull request which
   checks you ran and which existing failures, if any, are unrelated to your change.
4. Do not commit `bin/`, `obj/`, `publish/` or other build output.
5. If you add or upgrade a dependency, update [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
   Dependencies must be compatible with the WinFsp FLOSS exception described there.

## License

DriveLink is licensed under the [GNU AGPL-3.0](LICENSE), Copyright (C) 2026 Cyclone
Software, and is also offered under commercial licences. By submitting a contribution
you confirm that you have the right to submit it, and you grant Cyclone Software a
perpetual, worldwide, non-exclusive, royalty-free, irrevocable licence to use, modify
and distribute it under the AGPL-3.0 and under any other licence, including commercial
licences. You keep the copyright in your contribution.
