using System;
using System.Collections.Generic;
using System.Text;
using NightRunnersOnline.Core;

namespace NightRunnersOnline.Game
{
    /// <summary>
    /// Resolves car identifiers to the game's real car_carOrigin / ModelType definitions
    /// (instead of Addressables bundle filenames).
    /// </summary>
    public static class CarCatalog
    {
        private static readonly Dictionary<string, string> ResolveCache = new(StringComparer.OrdinalIgnoreCase);

        public static string Normalize(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
            }
            return sb.ToString().Trim('_');
        }

        public static bool TryGetModelType(string carName, out car_carOrigin.ModelType modelType)
        {
            modelType = car_carOrigin.ModelType.null_type;
            if (string.IsNullOrWhiteSpace(carName)) return false;

            string trimmed = carName.Trim();
            if (Enum.TryParse(trimmed, true, out car_carOrigin.ModelType parsed) &&
                parsed != car_carOrigin.ModelType.null_type)
            {
                modelType = parsed;
                return true;
            }

            // Try matching against CarParent.carList_ entries (modelType / chassisType / object name)
            try
            {
                var origin = FindOrigin(trimmed);
                if (origin != null && origin.modelType != car_carOrigin.ModelType.null_type)
                {
                    modelType = origin.modelType;
                    return true;
                }
            }
            catch { }

            // Fuzzy match against ModelType enum names (handles older names like "sannislivisa89" or prefab names)
            string wanted = Normalize(trimmed);
            if (wanted.Length < 3) return false;
            string wantedDigits = OnlyDigits(wanted);
            string wantedAlpha = OnlyLetters(wanted);

            car_carOrigin.ModelType best = car_carOrigin.ModelType.null_type;
            int bestScore = 0;

            foreach (car_carOrigin.ModelType mt in Enum.GetValues(typeof(car_carOrigin.ModelType)))
            {
                if (mt == car_carOrigin.ModelType.null_type) continue;
                string norm = Normalize(mt.ToString());
                if (norm == wanted)
                {
                    modelType = mt;
                    return true;
                }

                string normAlpha = OnlyLetters(norm);
                string normDigits = OnlyDigits(norm);
                int score = 0;

                if (norm.Contains(wanted) || wanted.Contains(norm)) score += 40;
                if (normAlpha.Contains(wantedAlpha) || wantedAlpha.Contains(normAlpha)) score += 20;
                if (wantedAlpha.StartsWith("sannislivisa") && normAlpha.StartsWith("sannislivisa")) score += 15;
                if (wantedAlpha.StartsWith("sannissykina") && normAlpha.StartsWith("sannissykina")) score += 15;
                if (wantedAlpha.StartsWith("korschen") && normAlpha.StartsWith("korschen")) score += 15;
                if (wantedAlpha.StartsWith("kymoto") && normAlpha.StartsWith("kymoto")) score += 15;

                // Match year/chassis numbers (e.g. 89 / 1989, 98 / 1998, 99 / 1999, 180, 200, 911, 2001)
                if (wantedDigits.Length >= 2)
                {
                    for (int len = Math.Min(4, wantedDigits.Length); len >= 2; len--)
                    {
                        for (int i = 0; i <= wantedDigits.Length - len; i++)
                        {
                            string sub = wantedDigits.Substring(i, len);
                            if (normDigits.Contains(sub))
                            {
                                score += len * 8;
                                i = wantedDigits.Length; // count best substring once per length
                                break;
                            }
                        }
                    }
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = mt;
                }
            }

            if (best != car_carOrigin.ModelType.null_type && bestScore >= 25)
            {
                modelType = best;
                return true;
            }

            return false;
        }

        private static bool _loggedMissingOrigin;

        public static car_carOrigin FindOrigin(string carName)
        {
            if (string.IsNullOrWhiteSpace(carName)) return null;
            try
            {
                string wanted = Normalize(carName);
                bool hasEnum = Enum.TryParse(carName.Trim(), true, out car_carOrigin.ModelType mt) &&
                               mt != car_carOrigin.ModelType.null_type;

                car_carOrigin MatchList(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<car_carOrigin> arr)
                {
                    if (arr == null || arr.Length == 0) return null;
                    car_carOrigin chassisMatch = null;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var origin = arr[i];
                        if (origin == null) continue;
                        if (hasEnum && origin.modelType == mt) return origin;

                        string originNorm = Normalize(origin.modelType.ToString());
                        if (originNorm == wanted) return origin;

                        string chassisNorm = Normalize(origin.chassisType.ToString());
                        if (chassisNorm == wanted) chassisMatch ??= origin;

                        try
                        {
                            if (origin.carOrigin_chassis != null && Normalize(origin.carOrigin_chassis.name) == wanted)
                                chassisMatch ??= origin;
                        }
                        catch { }
                    }
                    return chassisMatch;
                }

                var god = GodConstant.Instance;
                var parent = god != null ? god.carParent : null;
                var hit = MatchList(parent != null ? parent.carList_ : null);
                if (hit != null) return hit;

                // Fallback: search ALL loaded car_carOrigin ScriptableObjects in memory (carList_ is often null/empty in free roam!)
                var all = UnityEngine.Resources.FindObjectsOfTypeAll<car_carOrigin>();
                hit = MatchList(all);
                if (hit != null) return hit;

                if (!_loggedMissingOrigin)
                {
                    _loggedMissingOrigin = true;
                    Session.Log?.LogWarning($"FindOrigin returned null for '{carName}' (carList_={parent?.carList_?.Length ?? 0}, Resources={all?.Length ?? 0})");
                }
                return null;
            }
            catch { return null; }
        }

        public static string Resolve(string carName)
        {
            if (string.IsNullOrWhiteSpace(carName)) return null;
            if (ResolveCache.TryGetValue(carName, out string cached)) return cached;

            string result = TryGetModelType(carName, out var mt) ? mt.ToString() : null;
            ResolveCache[carName] = result;
            if (result != null)
                Session.Log?.LogInfo($"سيارة: {carName} -> {result}");
            return result;
        }

        public static string DisplayName(string carName)
        {
            if (string.IsNullOrWhiteSpace(carName)) return "";
            if (TryGetModelType(carName, out var mt))
            {
                try
                {
                    var god = GodConstant.Instance;
                    if (god != null)
                    {
                        string pretty = god.carModelName(mt, false);
                        if (!string.IsNullOrWhiteSpace(pretty)) return pretty;
                    }
                }
                catch { }
                return mt.ToString().Replace('_', ' ');
            }
            return carName;
        }

        private static string OnlyDigits(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) if (char.IsDigit(c)) sb.Append(c);
            return sb.ToString();
        }

        private static string OnlyLetters(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) if (char.IsLetter(c)) sb.Append(c);
            return sb.ToString();
        }
    }
}
