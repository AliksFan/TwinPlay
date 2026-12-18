using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TwinPlay
{
    internal static class RoomInvitation
    {
        private const string Digits = @"[0-9]+(?:[ \t\u00a0\u3000\-－–—]+[0-9]+)*";
        private static readonly Regex WholeInput = new Regex(@"\A[\s,，、;/；]*" + Digits +
            @"(?:[\r\n,，、;/；]+" + @"\s*" + Digits + @")*[\s,，、;/；]*\z");
        private static readonly Regex Invitation = new Regex(
            @"(?:房间号码?|房号|(?<![a-z])room\s+(?:code|number))\s*[:：#]?\s*(?<code>" + Digits + ")",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex RoomContext = new Regex(
            @"TwinPlay|房间|房号|放映厅|同看|一起看|(?<![a-z])(?:join\s+(?:(?:my|our|the|a|this)\s+)?room|room\s+invite)(?![a-z])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex WebAddress = new Regex(@"https?://\S+", RegexOptions.IgnoreCase);
        private static readonly Regex IndependentCode = new Regex(
            @"(?<![0-9A-Za-z_])(?<![0-9][-－–—])[0-9]{8}(?![0-9A-Za-z_]|[-－–—][0-9])");
        private static readonly Regex SeparatedDate = new Regex(@"\A\s*[0-9]{4}[-/]([0-9]{1,2})[-/]([0-9]{1,2})\s*\z");
        private static readonly Regex DigitRuns = new Regex(Digits);
        private static readonly Regex DigitGroups = new Regex("[0-9]+");

        public static string[] FindCodes(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || SeparatedDate.IsMatch(text))
                return new string[0];

            if (WholeInput.IsMatch(text))
                return DigitRuns.Matches(text).Cast<Match>().SelectMany(match => ReadRun(match.Value)).Distinct().ToArray();

            text = WebAddress.Replace(text, " ");
            if (!RoomContext.IsMatch(text) && !Invitation.IsMatch(text))
                return new string[0];

            var explicitCodes = Invitation.Matches(text).Cast<Match>().Select(match => match.Groups["code"])
                .SelectMany(group => ReadRun(group.Value).Select(code => new { group.Index, Code = code }));
            var candidates = IndependentCode.Matches(text).Cast<Match>()
                .Where(match => !LooksLikeDate(match.Value)).Select(match => new { match.Index, Code = match.Value });
            return explicitCodes.Concat(candidates).OrderBy(candidate => candidate.Index)
                .Select(candidate => candidate.Code).Distinct().ToArray();
        }

        private static bool LooksLikeDate(string code)
        {
            DateTime date;
            return DateTime.TryParseExact(code, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) &&
                date.Year >= 1900 && date.Year <= 2099;
        }

        private static List<string> ReadRun(string run)
        {
            var codes = new List<string>();
            var pending = new StringBuilder(8);
            foreach (Match group in DigitGroups.Matches(run))
            {
                pending.Append(group.Value);
                if (pending.Length > 8)
                    return new List<string>();
                if (pending.Length == 8)
                {
                    codes.Add(pending.ToString());
                    pending.Clear();
                }
            }
            if (pending.Length > 0)
                codes.Clear();
            return codes;
        }
    }
}
