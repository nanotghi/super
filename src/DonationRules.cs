using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SupermarketChaosChzzk
{
    /// <summary>
    /// "1000=Shake | 5000=Explode | 10000=LowGravity+Explode" 형식의 규칙.
    /// 후원 금액 이하의 가장 큰 기준 금액에 해당하는 효과들을 실행합니다.
    /// </summary>
    public sealed class DonationRules
    {
        public sealed class Rule
        {
            public long MinAmount;
            public string[] Effects;
        }

        private readonly List<Rule> _rules;

        public IReadOnlyList<Rule> Rules => _rules;

        private DonationRules(List<Rule> rules) { _rules = rules; }

        public static DonationRules Parse(string text, Action<string> warn)
        {
            var rules = new List<Rule>();
            foreach (var raw in (text ?? "").Split(new[] { '|', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var part = raw.Trim();
                if (part.Length == 0) continue;
                int eq = part.IndexOf('=');
                if (eq <= 0)
                {
                    warn?.Invoke($"규칙 형식 오류(무시): '{part}'");
                    continue;
                }
                var amountText = part.Substring(0, eq).Trim().Replace(",", "");
                if (!long.TryParse(amountText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount))
                {
                    warn?.Invoke($"금액 형식 오류(무시): '{part}'");
                    continue;
                }
                var effects = part.Substring(eq + 1)
                    .Split(new[] { '+', ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(e => e.Trim())
                    .Where(e => e.Length > 0)
                    .ToArray();
                rules.Add(new Rule { MinAmount = amount, Effects = effects });
            }
            rules.Sort((a, b) => b.MinAmount.CompareTo(a.MinAmount)); // 큰 금액 우선
            return new DonationRules(rules);
        }

        public string[] Match(long amount)
        {
            foreach (var r in _rules)
                if (amount >= r.MinAmount) return r.Effects;
            return Array.Empty<string>();
        }
    }
}
