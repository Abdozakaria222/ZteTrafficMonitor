# Release process

1. Update `<Version>` (and the assembly/file versions) in `Directory.Build.props` and
   `AppInfo.Version` in `src/ZteTrafficMonitor.Core/AppInfo.cs`.
2. Run `Build.bat` - everything must build and all tests must pass.
3. Run `Publish.bat`. It runs the tests again, publishes the dashboard, the service and ZteDiag as
   one self-contained `win-x64` folder, copies the scripts and documentation, removes any private
   file that might have slipped in, and creates `release\ZteTrafficMonitor-<version>-win-x64.zip`.
4. Test the zip on a clean Windows PC: `Install.bat`, diagnostic, one day of collection,
   `Uninstall.bat` (keep history), reinstall (history must still be there).
5. Push the source (`UploadToGitHub.bat`) and create a GitHub release with the zip attached.
   The `build` workflow also produces the zip as an artifact for every push to `main`.

Checklist before publishing:

- [ ] No `*.db`, `*.cred`, keys, diagnostic reports or logs in the repository or the zip.
- [ ] `README.md` and `docs/ROUTER_COMPATIBILITY.md` reflect what was actually tested.
- [ ] Release notes mention database migrations (if any) and known limitations.

Optional: sign `ZteTrafficMonitor.exe`, `ZteTrafficMonitor.Service.exe` and `ZteDiag.exe` with a
code-signing certificate to avoid SmartScreen warnings (never commit the certificate).
