# Translating the UI

The English text passed to `Loc.T` is the lookup key and the default language.
The Russian catalog is `src/SilksongCoop.Core/Localization/Strings.ru.xml`.
The build embeds it in `SilksongCoop.Core.dll`.

1. Copy the catalog for a new language and update its `language` attribute.
2. Keep each `key` exactly as written in the English UI. Use unique keys.
   Translate the element text. Retain format items such as `{0:F1}` and
   escape XML markup such as `<b>` as `&lt;b&gt;`.
3. Declare the catalog as an embedded resource with a fixed `LogicalName` and `WithCulture="false"` so it stays in Core.
   Add the language to `CoopLanguage`, `Loc` and the language selector.
4. Pass English string literals to `Loc.T` at their source. `LocTests` checks
   these calls in Mod sources against the embedded Russian catalog. Run it with
   `dotnet test tests/SilksongCoop.Tests --filter FullyQualifiedName~LocTests`,
   then check the F10 menu and HUD with the packaged DLLs.

An omitted translation uses the English text at runtime. Add the Russian entry
with each new `Loc.T` call to keep CI green.

Verified in the 4.0.4 audit: the catalog check reported a missing Russian key for
the unsafe-ground bench revive. After adding it, all 1,917 tests passed. The
[revive coordinator](../src/SilksongCoop.Mod/Coordinators/ReviveLifecycleCoordinator.cs#L270)
translates built-in messages at their call sites and still accepts caller-supplied
messages through `FallbackFromPartnerRevive`. The source check covers literal
`Loc.T` keys in Mod sources. If new code supplies keys through another wrapper,
extend the check to cover that wrapper.
