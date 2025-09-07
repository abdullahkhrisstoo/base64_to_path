using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Text;

namespace base64_to_path
{
    class Program
    {
        static bool IsAffirmative(string? s)
            => !string.IsNullOrWhiteSpace(s) &&
               (s.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("true", StringComparison.OrdinalIgnoreCase));

        static string Prompt(string label, bool required = true, string? @default = null, bool yesUsesDefault = true)
        {
            Console.Write($"{label}{(@default != null ? $" [{@default}]" : "")}: ");
            var s = Console.ReadLine();

            if (yesUsesDefault && (string.IsNullOrWhiteSpace(s) || IsAffirmative(s)))
                s = @default;

            if (required && string.IsNullOrWhiteSpace(s))
                throw new Exception($"Missing value for: {label}");

            return s ?? string.Empty;
        }

        static int PromptIndex(string label, int maxExclusive, int? @default = null)
        {
            while (true)
            {
                var d = @default.HasValue ? $" [{@default.Value}]" : "";
                Console.Write($"{label}{d}: ");
                var s = Console.ReadLine();

                if (string.IsNullOrWhiteSpace(s) && @default.HasValue) return @default.Value;
                if (int.TryParse(s, out var i) && i >= 0 && i < maxExclusive) return i;

                Console.WriteLine("Invalid index. Try again.");
            }
        }

        static bool PromptYesNo(string label, bool @default = true)
        {
            while (true)
            {
                Console.Write($"{label} [{(@default ? "Y/n" : "y/N")}]: ");
                var s = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(s)) return @default;
                if (s is "y" or "yes") return true;
                if (s is "n" or "no") return false;
            }
        }

        // ====== File & base64 helpers ======
        static string SanitizeFileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "file";
            var only = name.Replace('\\', '/');
            var last = only.Contains('/') ? only[(only.LastIndexOf('/') + 1)..] : only;
            foreach (var c in Path.GetInvalidFileNameChars())
                last = last.Replace(c, '_');
            last = last.Trim().Trim('.');
            return string.IsNullOrWhiteSpace(last) ? "file" : last;
        }

        static string EnsureExtension(string fileName, string fallback = ".bin")
        {
            var ext = Path.GetExtension(fileName);
            return string.IsNullOrWhiteSpace(ext) ? fileName + fallback : fileName;
        }

        static string NormalizeFallbackExt(string? ext, string fallback = ".bin")
        {
            if (string.IsNullOrWhiteSpace(ext) || IsAffirmative(ext)) return fallback;
            ext = ext.Trim();
            if (!ext.StartsWith(".")) ext = "." + ext;
            return ext;
        }

        static string StripDataUrlPrefix(string b64)
        {
            // supports data:*;base64,AAAA...
            var idx = b64.IndexOf(";base64", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var comma = b64.IndexOf(',', 0);
                if (comma >= 0 && comma < b64.Length - 1)
                    return b64[(comma + 1)..];
            }
            return b64;
        }

        static byte[]? TryDecodeBase64(string? b64)
        {
            if (string.IsNullOrWhiteSpace(b64)) return null;
            var clean = StripDataUrlPrefix(b64);

            // remove all whitespace/newlines robustly
            var sb = new StringBuilder(clean.Length);
            foreach (var ch in clean)
                if (!char.IsWhiteSpace(ch)) sb.Append(ch);
            clean = sb.ToString();

            try { return Convert.FromBase64String(clean); }
            catch { return null; }
        }

        static void EnsureDirectory(string path)
        {
            if (!Directory.Exists(path))
                Directory.CreateDirectory(path);
        }

        // ====== DB helpers ======
        static SqlDbType GuessSqlType(Type t)
        {
            if (t == typeof(int) || t == typeof(short) || t == typeof(byte)) return SqlDbType.Int;
            if (t == typeof(long)) return SqlDbType.BigInt;
            if (t == typeof(Guid)) return SqlDbType.UniqueIdentifier;
            return SqlDbType.NVarChar; // fallback
        }

        static object CoerceIdForSql(object idVal, SqlDbType idDbType)
        {
            try
            {
                return idDbType switch
                {
                    SqlDbType.Int => (idVal is int i) ? i : Convert.ToInt32(idVal),
                    SqlDbType.BigInt => (idVal is long l) ? l : Convert.ToInt64(idVal),
                    SqlDbType.UniqueIdentifier => (idVal is Guid g) ? g : Guid.Parse(Convert.ToString(idVal) ?? string.Empty),
                    _ => Convert.ToString(idVal) ?? string.Empty
                };
            }
            catch
            {
                return Convert.ToString(idVal) ?? string.Empty;
            }
        }

        static string IdToString(object idVal)
        {
            return idVal switch
            {
                int i => i.ToString(),
                long l => l.ToString(),
                Guid g => g.ToString(),
                _ => Convert.ToString(idVal) ?? "id"
            };
        }

        static bool LooksLikeSelect(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            var t = text.TrimStart();
            return t.StartsWith("select ", StringComparison.OrdinalIgnoreCase)
                   || t.StartsWith("with ", StringComparison.OrdinalIgnoreCase); // CTEs
        }

        static bool TableExists(SqlConnection conn, string schemaAndName)
        {
            var parts = schemaAndName.Split('.', 2);
            var schema = parts.Length == 2 ? parts[0] : "dbo";
            var name = parts.Length == 2 ? parts[1] : parts[0];

            using var cmd = new SqlCommand(@"
                SELECT 1
                FROM sys.tables t
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                WHERE s.name = @schema AND t.name = @name;", conn);
            cmd.Parameters.AddWithValue("@schema", schema);
            cmd.Parameters.AddWithValue("@name", name);
            cmd.CommandTimeout = 60;
            return cmd.ExecuteScalar() != null;
        }

        // ====== Main ======
        static void Main(string[] args)
        {
            // Default connection string (press Enter or type y/yes to accept it)
            string defaultConn =
                "Server=91.106.105.138;Database=farmer;User Id=sa;Password=SeagullP@ssw0rd;Encrypt=True;TrustServerCertificate=True;MultipleActiveResultSets=true;Connection Timeout=60";

            try
            {
                Console.WriteLine("=== Base64 -> files -> DB path updater (interactive) ===");

                // First prompt: Enter/y/yes uses default; detect if user pasted SELECT instead
                var first = Prompt("Connection string", required: true, @default: defaultConn, yesUsesDefault: true).Trim();

                string connStr;
                string selectSql;

                if (LooksLikeSelect(first))
                {
                    // User pasted SELECT at the connection prompt
                    selectSql = first;
                    connStr = Prompt("Connection string (you pasted a SELECT first)", required: true, @default: defaultConn, yesUsesDefault: true);
                }
                else
                {
                    connStr = first;
                    selectSql = Prompt("Paste your SELECT (must return rows)", required: true, @default: null, yesUsesDefault: false);
                }

                using var conn = new SqlConnection(connStr);
                conn.Open();

                using var selectCmd = new SqlCommand(selectSql, conn)
                {
                    CommandType = CommandType.Text,
                    CommandTimeout = 300
                };
                using var rdr = selectCmd.ExecuteReader();

                if (!rdr.HasRows)
                {
                    Console.WriteLine("No rows returned by your SELECT. Nothing to do.");
                    Console.WriteLine("Press any key to exit...");
                    Console.ReadKey();
                    return;
                }

                // Show columns and let user choose indexes
                var colNames = new List<string>();
                var colTypes = new List<Type>();
                Console.WriteLine("\nColumns returned:");
                for (int i = 0; i < rdr.FieldCount; i++)
                {
                    var nm = rdr.GetName(i);
                    var tp = rdr.GetFieldType(i);
                    colNames.Add(nm);
                    colTypes.Add(tp);
                    Console.WriteLine($"  [{i}] {nm} ({tp.Name})");
                }

                Console.WriteLine();
                var idxId = PromptIndex("Pick index for Id column", colNames.Count);
                var idxB64 = PromptIndex("Pick index for FileContent (base64) column", colNames.Count);
                var idxFileName = PromptIndex("Pick index for FileName column", colNames.Count);

                // Suggested defaults for your case; you can type y/yes/Enter to accept
                var suggestedTable = "dbo.IdentificationFarmer"; // default suggestion; you will change to your actual table
                var updateTable = Prompt("Table name to UPDATE", required: true, @default: suggestedTable, yesUsesDefault: true);
                if (string.Equals(updateTable, "yes", StringComparison.OrdinalIgnoreCase)) updateTable = suggestedTable;

                // Validate table exists; re-prompt until valid
                while (!TableExists(conn, updateTable))
                {
                    Console.WriteLine($"Table '{updateTable}' not found. Try again (e.g., dbo.FarmerIdentifications).");
                    updateTable = Prompt("Table name to UPDATE", required: true, @default: "dbo.FarmerIdentifications", yesUsesDefault: true);
                }

                var suggestedUpdateCol = colNames[idxB64];
                var updateContentCol = Prompt("Column to UPDATE with the new path", required: true, @default: suggestedUpdateCol, yesUsesDefault: true);
                if (string.Equals(updateContentCol, "yes", StringComparison.OrdinalIgnoreCase)) updateContentCol = suggestedUpdateCol;

                var outDir = Prompt("Output folder (physical path for files)", required: true, @default: null, yesUsesDefault: false);
                var relPrefix = Prompt("Relative prefix to store in DB", required: true, @default: "/uploads/farmers", yesUsesDefault: true);
                if (!relPrefix.StartsWith("/")) relPrefix = "/" + relPrefix.Trim();

                var fallbackExt = NormalizeFallbackExt(Prompt("Fallback extension if filename has none", required: true, @default: ".bin", yesUsesDefault: true), ".bin");
                var skipExist = PromptYesNo("Skip writing when file already exists?", true);

                // Final summary + confirm
                Console.WriteLine("\n--- Confirm ---");
                Console.WriteLine($"Table to UPDATE       : {updateTable}");
                Console.WriteLine($"Id column             : {colNames[idxId]}");
                Console.WriteLine($"Content (base64) col  : {colNames[idxB64]}  -> will be UPDATED to relative path");
                Console.WriteLine($"FileName column       : {colNames[idxFileName]}");
                Console.WriteLine($"Output folder         : {outDir}");
                Console.WriteLine($"Relative prefix       : {relPrefix}");
                Console.WriteLine($"Fallback extension    : {fallbackExt}");
                Console.WriteLine($"Skip existing files   : {skipExist}");
                if (!PromptYesNo("Proceed?", true))
                {
                    Console.WriteLine("Cancelled.");
                    Console.WriteLine("Press any key to exit...");
                    Console.ReadKey();
                    return;
                }

                EnsureDirectory(outDir);
                relPrefix = relPrefix.TrimEnd('/');

                // Prepare UPDATE with parameter types matching chosen Id column
                var idFieldType = colTypes[idxId];
                var idDbType = GuessSqlType(idFieldType);
                var updateSql = $"UPDATE {updateTable} SET [{updateContentCol}] = @p_path WHERE [{colNames[idxId]}] = @p_id";
                using var updateCmd = new SqlCommand(updateSql, conn) { CommandTimeout = 300 };
                var pId = updateCmd.Parameters.Add("@p_id", idDbType);
                var pPath = updateCmd.Parameters.Add("@p_path", SqlDbType.NVarChar, -1);

                // Process loop
                int total = 0, written = 0, updated = 0, failed = 0;

                Console.WriteLine("\nProcessing rows...");
                while (rdr.Read())
                {
                    total++;
                    try
                    {
                        object idVal = rdr.GetValue(idxId);
                        var idForName = IdToString(idVal);

                        string rawFileName = rdr.IsDBNull(idxFileName)
                            ? ""
                            : Convert.ToString(rdr.GetValue(idxFileName)) ?? "";

                        string b64 = rdr.IsDBNull(idxB64)
                            ? ""
                            : Convert.ToString(rdr.GetValue(idxB64)) ?? "";

                        var safeName = SanitizeFileName(rawFileName);
                        safeName = EnsureExtension(safeName, fallbackExt);

                        var newName = $"{idForName}_{safeName}";
                        var physical = Path.Combine(outDir, newName);
                        var relative = $"{relPrefix}/{newName}";

                        var bytes = TryDecodeBase64(b64);
                        if (bytes is null || bytes.Length == 0)
                        {
                            Console.WriteLine($"[WARN] Id={idForName} decode failed or empty base64. Skipped.");
                            failed++;
                            continue;
                        }

                        if (!(skipExist && File.Exists(physical)))
                        {
                            File.WriteAllBytes(physical, bytes);
                            written++;
                        }

                        // Update DB with relative path
                        pId.Value = CoerceIdForSql(idVal, idDbType);
                        pPath.Value = relative;
                        var rows = updateCmd.ExecuteNonQuery();
                        if (rows > 0) updated++;
                        else Console.WriteLine($"[WARN] Id={idForName} update returned 0 rows.");
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Console.WriteLine($"[ERR ] Row failed: {ex.Message}");
                    }
                }

                Console.WriteLine("\n=== Done ===");
                Console.WriteLine($"Scanned : {total}");
                Console.WriteLine($"Files   : {written} {(skipExist ? "(skip-existing=ON)" : "")}");
                Console.WriteLine($"Updated : {updated}");
                Console.WriteLine($"Failed  : {failed}");
            }
            catch (Exception ex)
            {
                Console.WriteLine("FATAL: " + ex.Message);
            }

            Console.WriteLine("\nPress any key to exit...");
            Console.ReadKey();
        }
    }
}
