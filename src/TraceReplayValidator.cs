using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AiTeammate
{
    /// <summary>
    /// Zero-dependency strict-C#-5 JSON parser for BattleTraces and SimWorkerServer payloads.
    /// </summary>
    public static class MiniJson
    {
        public static object Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int idx = 0;
            // Strip UTF-8 BOM if present
            if (json.Length > 0 && json[0] == '\uFEFF') idx = 1;
            SkipWs(json, ref idx);
            if (idx >= json.Length) return null;
            return ParseValue(json, ref idx);
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            return Parse(json) as Dictionary<string, object>;
        }

        private static void SkipWs(string s, ref int idx)
        {
            while (idx < s.Length)
            {
                char c = s[idx];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') idx++;
                else break;
            }
        }

        private static object ParseValue(string s, ref int idx)
        {
            SkipWs(s, ref idx);
            if (idx >= s.Length) throw new FormatException("Unexpected end of JSON");
            char c = s[idx];
            if (c == '{') return ParseDict(s, ref idx);
            if (c == '[') return ParseArray(s, ref idx);
            if (c == '"') return ParseString(s, ref idx);
            if (c == 't' && MatchLiteral(s, idx, "true")) { idx += 4; return true; }
            if (c == 'f' && MatchLiteral(s, idx, "false")) { idx += 5; return false; }
            if (c == 'n' && MatchLiteral(s, idx, "null")) { idx += 4; return null; }
            if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(s, ref idx);
            throw new FormatException("Unexpected token '" + c + "' at index " + idx);
        }

        private static bool MatchLiteral(string s, int idx, string lit)
        {
            if (idx + lit.Length > s.Length) return false;
            return string.Compare(s, idx, lit, 0, lit.Length, StringComparison.Ordinal) == 0;
        }

        private static Dictionary<string, object> ParseDict(string s, ref int idx)
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            idx++; // '{'
            SkipWs(s, ref idx);
            if (idx < s.Length && s[idx] == '}') { idx++; return dict; }
            while (idx < s.Length)
            {
                SkipWs(s, ref idx);
                if (idx >= s.Length || s[idx] != '"')
                    throw new FormatException("Expected string key at index " + idx);
                string key = ParseString(s, ref idx);
                SkipWs(s, ref idx);
                if (idx >= s.Length || s[idx] != ':')
                    throw new FormatException("Expected ':' at index " + idx);
                idx++;
                object val = ParseValue(s, ref idx);
                dict[key] = val;
                SkipWs(s, ref idx);
                if (idx < s.Length && s[idx] == ',') { idx++; continue; }
                if (idx < s.Length && s[idx] == '}') { idx++; return dict; }
                throw new FormatException("Expected ',' or '}' at index " + idx);
            }
            throw new FormatException("Unterminated JSON object");
        }

        private static List<object> ParseArray(string s, ref int idx)
        {
            var list = new List<object>();
            idx++; // '['
            SkipWs(s, ref idx);
            if (idx < s.Length && s[idx] == ']') { idx++; return list; }
            while (idx < s.Length)
            {
                list.Add(ParseValue(s, ref idx));
                SkipWs(s, ref idx);
                if (idx < s.Length && s[idx] == ',') { idx++; continue; }
                if (idx < s.Length && s[idx] == ']') { idx++; return list; }
                throw new FormatException("Expected ',' or ']' at index " + idx);
            }
            throw new FormatException("Unterminated JSON array");
        }

        private static string ParseString(string s, ref int idx)
        {
            idx++; // '"'
            var sb = new StringBuilder();
            while (idx < s.Length)
            {
                char c = s[idx++];
                if (c == '"') return sb.ToString();
                if (c == '\\')
                {
                    if (idx >= s.Length) throw new FormatException("Unterminated escape");
                    char esc = s[idx++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (idx + 4 > s.Length) throw new FormatException("Invalid unicode escape");
                            string hex = s.Substring(idx, 4);
                            idx += 4;
                            sb.Append((char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            throw new FormatException("Unterminated string");
        }

        private static object ParseNumber(string s, ref int idx)
        {
            int start = idx;
            bool isFloat = false;
            if (s[idx] == '-') idx++;
            while (idx < s.Length && s[idx] >= '0' && s[idx] <= '9') idx++;
            if (idx < s.Length && s[idx] == '.')
            {
                isFloat = true;
                idx++;
                while (idx < s.Length && s[idx] >= '0' && s[idx] <= '9') idx++;
            }
            if (idx < s.Length && (s[idx] == 'e' || s[idx] == 'E'))
            {
                isFloat = true;
                idx++;
                if (idx < s.Length && (s[idx] == '+' || s[idx] == '-')) idx++;
                while (idx < s.Length && s[idx] >= '0' && s[idx] <= '9') idx++;
            }
            string numStr = s.Substring(start, idx - start);
            if (!isFloat)
            {
                long lv;
                if (long.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out lv))
                    return lv;
            }
            double dv;
            if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out dv))
                return dv;
            throw new FormatException("Invalid number: " + numStr);
        }

        public static string GetString(Dictionary<string, object> d, string key, string defVal)
        {
            if (d == null) return defVal;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return defVal;
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static int GetInt(Dictionary<string, object> d, string key, int defVal)
        {
            if (d == null) return defVal;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is long) return (int)(long)v;
            if (v is int) return (int)v;
            if (v is double) return (int)(double)v;
            int parsed;
            if (int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out parsed)) return parsed;
            return defVal;
        }

        public static bool GetBool(Dictionary<string, object> d, string key, bool defVal)
        {
            if (d == null) return defVal;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is bool) return (bool)v;
            bool b;
            if (bool.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out b)) return b;
            return defVal;
        }

        public static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            if (!d.TryGetValue(key, out v)) return null;
            return v as Dictionary<string, object>;
        }

        public static List<object> GetList(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            if (!d.TryGetValue(key, out v)) return null;
            return v as List<object>;
        }

        public static string EscapeString(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u" + ((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }

    public sealed class TraceDivergenceItem
    {
        public string FileName;
        public int LineNumber;
        public int Turn;
        public string Actor;
        public string Category; // "HiddenShuffleOrRng" | "MechanismGap" | "ParseError"
        public string CardId;
        public string Detail;
    }

    public sealed class TraceFileValidationResult
    {
        public string FileName;
        public string Status; // "Passed" | "PassedWithDivergences" | "SkippedFixture" | "SkippedMalformed" | "Failed"
        public string SkipOrFailReason;
        public int PlayerCount;
        public int EnemyCount;
        public int TotalEvents;
        public int TurnStartEvents;
        public int PlayCardEvents;
        public int EndTurnEvents;
        public int CleanPlaySteps;
        public int HiddenShuffleOrRngCount;
        public int MechanismGapCount;
        public string ResultTag;
        public int DurationMs;
    }

    public sealed class TraceValidationReport
    {
        public string DirectoryPath;
        public int TotalFiles;
        public int RealTraceFiles;
        public int SkippedFixtureFiles;
        public int SkippedMalformedFiles;
        public int FailedFiles;
        public int PassedFiles;
        public int PassedWithDivergencesFiles;
        public int TotalEvents;
        public int TotalPlayCardEvents;
        public int CleanPlaySteps;
        public int HiddenShuffleOrRngTotal;
        public int MechanismGapTotal;
        public List<TraceFileValidationResult> Files = new List<TraceFileValidationResult>();
        public List<TraceDivergenceItem> Divergences = new List<TraceDivergenceItem>();

        public string ToSummaryText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== TraceReplayValidator Report ===");
            sb.AppendLine("Directory: " + (DirectoryPath ?? ""));
            sb.AppendLine(string.Format(
                "Files: total={0}, real_traces={1}, skipped_fixture={2}, skipped_malformed={3}, failed={4}, clean_pass={5}, pass_with_divergences={6}",
                TotalFiles, RealTraceFiles, SkippedFixtureFiles, SkippedMalformedFiles, FailedFiles, PassedFiles, PassedWithDivergencesFiles));
            sb.AppendLine(string.Format(
                "Events: total={0}, play_card={1}, clean_steps={2}, hidden_shuffle_or_rng={3}, mechanism_gap={4}",
                TotalEvents, TotalPlayCardEvents, CleanPlaySteps, HiddenShuffleOrRngTotal, MechanismGapTotal));

            var byCat = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < Divergences.Count; i++)
            {
                string k = Divergences[i].Category ?? "Other";
                int prev;
                byCat.TryGetValue(k, out prev);
                byCat[k] = prev + 1;
            }
            if (byCat.Count > 0)
            {
                sb.Append("Divergence Breakdown: ");
                bool first = true;
                foreach (var kv in byCat)
                {
                    if (!first) sb.Append(", ");
                    sb.Append(kv.Key + "=" + kv.Value);
                    first = false;
                }
                sb.AppendLine();
            }

            int shown = Math.Min(15, Divergences.Count);
            for (int i = 0; i < shown; i++)
            {
                var d = Divergences[i];
                sb.AppendLine(string.Format("  [{0}] {1}:L{2} turn={3} actor={4} card={5} -> {6}",
                    d.Category, d.FileName, d.LineNumber, d.Turn, d.Actor, d.CardId, d.Detail));
            }
            return sb.ToString();
        }

        public string ToJson()
        {
            var sb = new StringBuilder(2048);
            sb.Append("{");
            sb.Append("\"directory\":\"").Append(MiniJson.EscapeString(DirectoryPath ?? "")).Append("\",");
            sb.Append("\"total_files\":").Append(TotalFiles).Append(",");
            sb.Append("\"real_trace_files\":").Append(RealTraceFiles).Append(",");
            sb.Append("\"skipped_fixture_files\":").Append(SkippedFixtureFiles).Append(",");
            sb.Append("\"skipped_malformed_files\":").Append(SkippedMalformedFiles).Append(",");
            sb.Append("\"failed_files\":").Append(FailedFiles).Append(",");
            sb.Append("\"passed_files\":").Append(PassedFiles).Append(",");
            sb.Append("\"passed_with_divergences_files\":").Append(PassedWithDivergencesFiles).Append(",");
            sb.Append("\"total_events\":").Append(TotalEvents).Append(",");
            sb.Append("\"total_play_card_events\":").Append(TotalPlayCardEvents).Append(",");
            sb.Append("\"clean_play_steps\":").Append(CleanPlaySteps).Append(",");
            sb.Append("\"hidden_shuffle_or_rng_total\":").Append(HiddenShuffleOrRngTotal).Append(",");
            sb.Append("\"mechanism_gap_total\":").Append(MechanismGapTotal).Append(",");
            sb.Append("\"divergences_sample\":[");
            int limit = Math.Min(30, Divergences.Count);
            for (int i = 0; i < limit; i++)
            {
                if (i > 0) sb.Append(",");
                var d = Divergences[i];
                sb.Append("{");
                sb.Append("\"file\":\"").Append(MiniJson.EscapeString(d.FileName ?? "")).Append("\",");
                sb.Append("\"line\":").Append(d.LineNumber).Append(",");
                sb.Append("\"turn\":").Append(d.Turn).Append(",");
                sb.Append("\"actor\":\"").Append(MiniJson.EscapeString(d.Actor ?? "")).Append("\",");
                sb.Append("\"category\":\"").Append(MiniJson.EscapeString(d.Category ?? "")).Append("\",");
                sb.Append("\"card\":\"").Append(MiniJson.EscapeString(d.CardId ?? "")).Append("\",");
                sb.Append("\"detail\":\"").Append(MiniJson.EscapeString(d.Detail ?? "")).Append("\"");
                sb.Append("}");
            }
            sb.Append("]}");
            return sb.ToString();
        }
    }

    /// <summary>
    /// Validates local BattleTrace JSONL datasets against structural and state-transition invariants,
    /// explicitly attributing divergences into HiddenShuffleOrRng vs MechanismGap.
    /// </summary>
    public static class TraceReplayValidator
    {
        public static string GetDefaultTracesDirectory()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "SlayTheSpire2", "logs", "BattleTraces");
        }

        public static TraceValidationReport ValidateDefaultDirectory()
        {
            return ValidateDirectory(GetDefaultTracesDirectory());
        }

        public static TraceValidationReport ValidateDirectory(string directoryPath)
        {
            var report = new TraceValidationReport();
            report.DirectoryPath = directoryPath ?? "";
            if (string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath))
            {
                return report;
            }

            string[] files = Directory.GetFiles(directoryPath, "*.jsonl");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            report.TotalFiles = files.Length;

            for (int i = 0; i < files.Length; i++)
            {
                TraceFileValidationResult r = ValidateFile(files[i], report.Divergences);
                report.Files.Add(r);
                report.TotalEvents += r.TotalEvents;
                report.TotalPlayCardEvents += r.PlayCardEvents;
                report.CleanPlaySteps += r.CleanPlaySteps;
                report.HiddenShuffleOrRngTotal += r.HiddenShuffleOrRngCount;
                report.MechanismGapTotal += r.MechanismGapCount;

                if (r.Status == "SkippedFixture")
                {
                    report.SkippedFixtureFiles++;
                }
                else if (r.Status == "SkippedMalformed")
                {
                    report.SkippedMalformedFiles++;
                }
                else if (r.Status == "Failed")
                {
                    report.RealTraceFiles++;
                    report.FailedFiles++;
                }
                else if (r.Status == "PassedWithDivergences")
                {
                    report.RealTraceFiles++;
                    report.PassedWithDivergencesFiles++;
                }
                else
                {
                    report.RealTraceFiles++;
                    report.PassedFiles++;
                }
            }

            return report;
        }

        public static TraceFileValidationResult ValidateFile(string filePath, List<TraceDivergenceItem> outDivergences)
        {
            var res = new TraceFileValidationResult();
            res.FileName = Path.GetFileName(filePath);
            if (!File.Exists(filePath))
            {
                res.Status = "SkippedMalformed";
                res.SkipOrFailReason = "file_not_found";
                return res;
            }

            string[] lines;
            try
            {
                lines = File.ReadAllLines(filePath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                res.Status = "SkippedMalformed";
                res.SkipOrFailReason = "read_error:" + ex.Message;
                return res;
            }

            if (lines.Length == 0)
            {
                res.Status = "SkippedMalformed";
                res.SkipOrFailReason = "empty_file";
                return res;
            }

            bool seenStart = false;
            bool seenEnd = false;
            int lastTurn = 0;
            var actorHands = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var actorEnergy = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var actorHp = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var enemyMaxIndex = -1;

            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                if (raw == null) continue;
                raw = raw.Trim();
                if (raw.Length > 0 && raw[0] == '\uFEFF') raw = raw.Substring(1).Trim();
                if (raw.Length == 0) continue;

                Dictionary<string, object> ev;
                try
                {
                    ev = MiniJson.ParseObject(raw);
                }
                catch (Exception ex)
                {
                    res.Status = "SkippedMalformed";
                    res.SkipOrFailReason = "json_parse_error_line_" + (i + 1) + ":" + ex.Message;
                    if (outDivergences != null)
                    {
                        outDivergences.Add(new TraceDivergenceItem
                        {
                            FileName = res.FileName,
                            LineNumber = i + 1,
                            Turn = lastTurn,
                            Actor = "",
                            Category = "ParseError",
                            CardId = "",
                            Detail = ex.Message
                        });
                    }
                    return res;
                }

                if (ev == null) continue;
                res.TotalEvents++;
                string evType = MiniJson.GetString(ev, "ev", "");

                if (evType == "battle_start")
                {
                    seenStart = true;
                    var pls = MiniJson.GetList(ev, "players");
                    var ens = MiniJson.GetList(ev, "enemies");
                    res.PlayerCount = pls != null ? pls.Count : 0;
                    res.EnemyCount = ens != null ? ens.Count : 0;
                    enemyMaxIndex = res.EnemyCount - 1;
                    if (res.PlayerCount == 0)
                    {
                        res.Status = "SkippedFixture";
                        res.SkipOrFailReason = "empty_players_fixture";
                        return res;
                    }
                }
                else if (evType == "turn_start")
                {
                    res.TurnStartEvents++;
                    int turn = MiniJson.GetInt(ev, "turn", 0);
                    if (turn < lastTurn)
                    {
                        res.MechanismGapCount++;
                        AddDiv(outDivergences, res.FileName, i + 1, turn, MiniJson.GetString(ev, "actor", ""),
                            "MechanismGap", "", "Non-monotonic turn: " + turn + " < " + lastTurn);
                    }
                    if (turn > lastTurn) lastTurn = turn;

                    var pls = MiniJson.GetList(ev, "players");
                    if (pls != null)
                    {
                        for (int p = 0; p < pls.Count; p++)
                        {
                            var pd = pls[p] as Dictionary<string, object>;
                            if (pd == null) continue;
                            string a = MiniJson.GetString(pd, "actor", "P" + (p + 1));
                            actorEnergy[a] = MiniJson.GetInt(pd, "energy", 0);
                            actorHp[a] = MiniJson.GetInt(pd, "hp", 0);

                            var hList = MiniJson.GetList(pd, "hand");
                            var hand = new List<string>();
                            if (hList != null)
                            {
                                for (int h = 0; h < hList.Count; h++)
                                {
                                    string cid = hList[h] as string;
                                    if (!string.IsNullOrEmpty(cid)) hand.Add(cid);
                                }
                            }
                            actorHands[a] = hand;
                        }
                    }

                    var ens = MiniJson.GetList(ev, "enemies");
                    if (ens != null && ens.Count - 1 > enemyMaxIndex)
                    {
                        enemyMaxIndex = ens.Count - 1;
                    }
                }
                else if (evType == "play_card")
                {
                    res.PlayCardEvents++;
                    int turn = MiniJson.GetInt(ev, "turn", 0);
                    string actor = MiniJson.GetString(ev, "actor", "");
                    string card = MiniJson.GetString(ev, "card", "");
                    int tgt = MiniJson.GetInt(ev, "tgt", -1);
                    int cost = MiniJson.GetInt(ev, "cost", -1);
                    int enBefore = MiniJson.GetInt(ev, "en_before", -1);
                    var post = MiniJson.GetDict(ev, "post");
                    var postSrc = post != null ? MiniJson.GetDict(post, "src") : null;
                    var postTgt = post != null ? MiniJson.GetDict(post, "tgt") : null;

                    bool stepClean = true;
                    if (turn <= 0 || string.IsNullOrEmpty(actor) || string.IsNullOrEmpty(card) || postSrc == null)
                    {
                        stepClean = false;
                        res.MechanismGapCount++;
                        AddDiv(outDivergences, res.FileName, i + 1, turn, actor, "MechanismGap", card,
                            "Missing required play_card fields (turn/actor/card/post.src)");
                    }
                    else
                    {
                        int postHp = MiniJson.GetInt(postSrc, "hp", 0);
                        int postEn = MiniJson.GetInt(postSrc, "en", 0);
                        int postBlk = MiniJson.GetInt(postSrc, "blk", 0);

                        if (postHp < 0 || postEn < 0 || postBlk < 0)
                        {
                            stepClean = false;
                            res.MechanismGapCount++;
                            AddDiv(outDivergences, res.FileName, i + 1, turn, actor, "MechanismGap", card,
                                string.Format("Negative post resource hp={0} en={1} blk={2}", postHp, postEn, postBlk));
                        }

                        if (tgt >= 0 && enemyMaxIndex >= 0 && tgt > enemyMaxIndex && postTgt == null)
                        {
                            stepClean = false;
                            res.MechanismGapCount++;
                            AddDiv(outDivergences, res.FileName, i + 1, turn, actor, "MechanismGap", card,
                                "Invalid target idx=" + tgt + " > maxEnemyIdx=" + enemyMaxIndex);
                        }

                        // Hand presence check: BattleTraceRecorder only snapshots hands at turn_start,
                        // so mid-turn drawn/created cards are expected under HiddenShuffleOrRng.
                        List<string> knownHand;
                        if (actorHands.TryGetValue(actor, out knownHand))
                        {
                            int cardIdx = IndexOfCard(knownHand, card);
                            if (cardIdx >= 0)
                            {
                                knownHand.RemoveAt(cardIdx);
                            }
                            else
                            {
                                stepClean = false;
                                res.HiddenShuffleOrRngCount++;
                                AddDiv(outDivergences, res.FileName, i + 1, turn, actor, "HiddenShuffleOrRng", card,
                                    "Card not present in turn_start hand snapshot (mid-turn draw, shuffle, or generated card)");
                            }
                        }

                        // Energy consistency note: P2 batch enqueue in BattleTrace may observe shared queued spend or X-cost/gain effects.
                        if (cost >= 0 && enBefore >= 0 && postEn != (enBefore - cost) && cost != 0)
                        {
                            // Attribute clearly if P2 or energy mismatch occurred.
                            stepClean = false;
                            res.MechanismGapCount++;
                            AddDiv(outDivergences, res.FileName, i + 1, turn, actor, "MechanismGap", card,
                                string.Format("Energy delta mismatch: en_before={0} cost={1} post_en={2}", enBefore, cost, postEn));
                        }

                        actorEnergy[actor] = postEn;
                        actorHp[actor] = postHp;
                    }

                    if (stepClean) res.CleanPlaySteps++;
                }
                else if (evType == "end_turn")
                {
                    res.EndTurnEvents++;
                }
                else if (evType == "battle_end")
                {
                    seenEnd = true;
                    res.ResultTag = MiniJson.GetString(ev, "result", "");
                    res.DurationMs = MiniJson.GetInt(ev, "duration_ms", 0);
                }
            }

            if (!seenStart)
            {
                res.Status = "SkippedMalformed";
                res.SkipOrFailReason = "missing_battle_start";
                return res;
            }
            if (!seenEnd)
            {
                res.Status = "Failed";
                res.SkipOrFailReason = "missing_battle_end";
                res.MechanismGapCount++;
                AddDiv(outDivergences, res.FileName, lines.Length, lastTurn, "", "MechanismGap", "", "Missing battle_end event");
                return res;
            }

            res.Status = (res.HiddenShuffleOrRngCount > 0 || res.MechanismGapCount > 0)
                ? "PassedWithDivergences"
                : "Passed";
            return res;
        }

        private static void AddDiv(List<TraceDivergenceItem> list, string file, int line, int turn, string actor, string cat, string card, string detail)
        {
            if (list == null) return;
            list.Add(new TraceDivergenceItem
            {
                FileName = file,
                LineNumber = line,
                Turn = turn,
                Actor = actor,
                Category = cat,
                CardId = card,
                Detail = detail
            });
        }

        private static int IndexOfCard(List<string> hand, string target)
        {
            if (hand == null || string.IsNullOrEmpty(target)) return -1;
            for (int i = 0; i < hand.Count; i++)
            {
                if (string.Equals(hand[i], target, StringComparison.OrdinalIgnoreCase)) return i;
            }
            // Also compare normalized suffix without "CARD." prefix
            string normTarget = NormalizeCardId(target);
            for (int i = 0; i < hand.Count; i++)
            {
                if (string.Equals(NormalizeCardId(hand[i]), normTarget, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return -1;
        }

        private static string NormalizeCardId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            if (id.StartsWith("CARD.", StringComparison.OrdinalIgnoreCase)) return id.Substring(5);
            return id;
        }
    }
}
