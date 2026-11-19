# Mac-only fonts

Windows draws the app with Segoe UI and Consolas, which Microsoft does not license for macOS. The Mac build uses
Microsoft's open-source equivalents instead (SIL Open Font License, license text beside each font):

- **Selawik** (Segoe UI stand-in, nearly the same metrics), release 1.01, https://github.com/microsoft/Selawik
- **Cascadia Mono** (in place of Consolas), release 2407.24, https://github.com/microsoft/cascadia-code

The `*.ttf.manifest` files map font weights to the static font files (Uno's font manifest format).
