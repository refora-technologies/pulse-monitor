# Translating Pulse

Pulse can be shown in any language. A translation is one text file, with the English and the
translation side by side. You don't need to build Pulse or know how to program.

## The file

Each language has a file in [`Languages`](../Languages), named by its code: `zh-CN.po` for
Simplified Chinese, `de.po` for German. If yours isn't there,
[ask for it](https://github.com/refora-technologies/pulse-monitor/discussions/categories/ideas)
and we'll add an empty one.

Open it with [Poedit](https://poedit.net), which is free, or with any text editor that saves
UTF-8. Every text looks like this:

```
#. {0}, {1}... are filled in by Pulse. Keep each one; they may change places.
#: ViewModels/SettingsViewModel.cs
msgid "{0} needs the sensor driver"
msgstr ""
```

Write your translation between the quotation marks after `msgstr`, and leave the rest alone.

- **`{0}` and `{1}`** stand for something Pulse fills in, such as a name or a number. Keep each
  one exactly as it is. They may go in a different order.
- **Lines starting with `#.`** are notes for you. A `msgctxt` line says where a text is used.
- **Tile names are short.** The in-game overlay has room for 23 letters, or 11 Chinese characters.
- **Names stay as they are:** Pulse, PawnIO, FACEIT, DirectX, and units such as MB/s.
- **Not sure, or no time?** Leave it empty. Pulse shows English for anything not translated, so
  an unfinished translation works.

Write the way you'd say it to a friend. Clear and natural matters more than word for word.

## See it in Pulse

1. Press Windows+R, paste `%APPDATA%\Refora\Pulse`, and press Enter.
2. Make a folder there called `languages` and copy your file into it.
3. Close Pulse from its tray icon and start it again.
4. Choose your language in the control panel, under System.

After each change to the file, copy it again and restart Pulse. Look for texts that are cut off
or read oddly where they appear. Take your copy out of the folder when you're done, as it's used
instead of the one in Pulse.

## Send it

Open a pull request with the changed file. If you haven't done that before, attach the file to a
[discussion](https://github.com/refora-technologies/pulse-monitor/discussions) instead and we'll
add it for you. Tell us if you'd like to be named in the release notes.

By sending a translation you agree to share it under Pulse's licence, GPL-3.0.

## When Pulse's texts change

New texts are added to your file, empty, and show in English until someone translates them.
Finished translations are kept. Nobody has to keep up with every release.

## For developers

Mark new text so it can be translated: `Lang.T("...")` in C#, `{v:T '...'}` in a window. Then run

```
python tests\checks\languages.py --update
```

and include the changed files in `Languages`. The checks fail when this is forgotten, and when a
translation has lost a `{0}`. The log and the diagnostics file stay in English on purpose.
