# Contributing

Thanks for taking a look. Small fixes and big ones are both welcome.

## Before you start

For anything bigger than a bug fix, open an issue first and say what you have in mind. It saves
you writing something that doesn't fit, and me having to say so after you've done the work.

## Running it

You need Windows, the .NET 11 SDK, Python 3 (`pip install openpyxl python-docx`) and Git Bash.

```
dotnet build Cloakwing.slnx -c Release
bash tests/run-all.sh
```

`run-all.sh` should end with everything passing. It uses its own data folder, pipe name and a
scratch registry key, so it won't touch an installed copy of Cloakwing or your real Office setup.
[RUN.md](RUN.md) explains the switches if you want to run pieces on their own.

## What I look for in a PR

- **Tests for detection changes.** If you add or change a rule, add a case to
  `tests/Sa.SelfTest` showing what it now catches, and make sure the leak tests still pass. A rule
  that catches one more thing but leaks something else isn't a win.
- **Rule packs stay locked.** After editing `rules/*.yaml`, run `cloakwing policy lock rules` and
  commit the new `.sha256` with it.
- **No network calls.** Nothing in the app, engine or sidebar may reach the internet. The donate
  and source buttons open a browser and that's the only exception.
- **The vault guard stays.** Changes that let any program other than the app or Word/Excel restore
  values won't be merged.
- **No real data.** Test documents must be synthetic. Don't commit anything that came from a real
  person, patient, study or employer, even "just for testing".

## Code style

Follow what's around you. Comments explain why, not what. Messages the user sees should be plain
English a non-technical person would understand.

## License of contributions

Cloakwing is licensed under the [Apache License 2.0](LICENSE). By opening a pull request you agree
that your contribution is licensed the same way (section 5 of the license). Every pull request is
reviewed before it's merged; see the [code signing policy](CODE_SIGNING_POLICY.md) for who reviews
and approves releases.
