## Summary

<!-- Describe what this PR changes and why. -->

## Type of Change
- [ ] Bug fix
- [ ] New feature
- [ ] UI / UX or accessibility improvement
- [ ] Rendering / performance / memory optimization
- [ ] Security / encryption / installer update
- [ ] Documentation / CI

## Verification Checklist
- [ ] `dotnet build WinPdf.slnx -c Release -p:Platform=x64` succeeds cleanly
- [ ] `dotnet test WinPdf.slnx -c Release -p:Platform=x64` passes all unit tests
- [ ] Checked both **Light** and **Dark** themes and responsive window resizing
- [ ] Verified changes maintain 100% offline, zero-telemetry behavior
- [ ] Confirmed no personal data, sample private PDFs, or build artifacts are included
