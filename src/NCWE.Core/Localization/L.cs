// SPDX-License-Identifier: GPL-3.0-only
// The interface texts of the projects below Studio, in Studio's language. A thin wrapper over NCWE.Studio.Loc: the English text is
// the key, and the translations live in Studio's own catalogs (NCWE.Studio/Localization/<code>.json).
// Code below NCWE.Studio cannot name Loc, so Studio hands its T, Code and Culture over at the start of Main
// (HookSetup.InstallEarly); before that, texts show in English.
// Logs, console lines and error texts stay English.
using System.Globalization;

namespace NCWE.Core;

public static class L
{
	private static Func<string, string>? _translate;

	private static Func<string>? _code;

	private static Func<CultureInfo>? _culture;

	private static bool _bound;

	// Called once by Studio with Loc.T, Loc.Code and Loc.Culture.
	public static void Use(Func<string, string> translate, Func<string> code, Func<CultureInfo> culture)
	{
		_translate = translate;
		_code = code;
		_culture = culture;
		_bound = true;
	}

	// Studio's interface language: en, fr, es, ja, pl or pt.
	public static string Code => Bind() && _code != null ? _code() : "en";

	// Studio's culture for shown texts: the app's own numbers, the language's names of months and days.
	public static CultureInfo Culture => Bind() && _culture != null ? _culture() : CultureInfo.CurrentCulture;

	// A text in Studio's language, else in English.
	public static string T(string english) => Bind() && _translate != null ? _translate(english) : english;

	// A format in Studio's language, filled with Studio's culture.
	public static string F(string english, params object?[] args)
	{
		try
		{
			return string.Format(Culture, T(english), args);
		}
		catch (FormatException)
		{
			return string.Format(Culture, english, args);
		}
	}

	private static bool Bind() => _bound;
}
