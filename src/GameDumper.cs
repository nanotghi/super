using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SupermarketChaosChzzk
{
    /// <summary>
    /// 게임 전용 효과를 만들기 위한 분석용 덤프.
    /// - types.txt : 게임 어셈블리의 클래스/필드/메서드 이름 목록 (코드 본문은 포함하지 않음)
    /// - scene_*.txt : 현재 씬의 오브젝트 계층과 붙어있는 컴포넌트 목록
    /// 결과는 BepInEx/ChzzkDump 폴더에 저장됩니다.
    /// </summary>
    internal static class GameDumper
    {
        private static readonly string[] ExcludedPrefixes =
        {
            "Unity", "System", "mscorlib", "Mono.", "netstandard", "Microsoft", "Newtonsoft", "com.unity",
            "BepInEx", "0Harmony", "HarmonyX", "MonoMod", "Mono", "SupermarketChaosChzzk", "Facepunch",
            "Steamworks", "Sirenix", "Cinemachine", "TextMeshPro", "DOTween", "Assembly-CSharp-firstpass",
        };

        public static string DumpDir => Path.Combine(Paths.BepInExRootPath, "ChzzkDump");

        private static bool IsGameAssembly(Assembly a)
        {
            var name = a.GetName().Name;
            if (name == "Assembly-CSharp") return true;
            if (a.IsDynamic) return false;
            string loc;
            try { loc = a.Location; } catch { return false; }
            if (string.IsNullOrEmpty(loc) || !loc.Replace('\\', '/').Contains("_Data/Managed")) return false;
            return !ExcludedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        }

        public static void DumpTypes(ManualLogSource log)
        {
            try
            {
                Directory.CreateDirectory(DumpDir);
                try { Assembly.Load("Assembly-CSharp"); } catch { /* 이미 로드됨 */ }

                var sb = new StringBuilder();
                sb.AppendLine($"# Supermarket Chaos type dump  ({DateTime.Now:yyyy-MM-dd HH:mm})  Unity {Application.unityVersion}  Game {Application.version}");

                var managedDir = Path.GetDirectoryName(typeof(GameObject).Assembly.Location) ?? "";
                foreach (var file in Directory.GetFiles(managedDir, "*.dll").OrderBy(f => f))
                    sb.AppendLine("# dll: " + Path.GetFileName(file));

                const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                         BindingFlags.Static | BindingFlags.DeclaredOnly;

                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies().Where(IsGameAssembly).OrderBy(a => a.GetName().Name))
                {
                    sb.AppendLine();
                    sb.AppendLine($"######## {asm.GetName().Name}");

                    Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }

                    foreach (var t in types.OrderBy(t => t.FullName))
                    {
                        if (t.Name.StartsWith("<")) continue; // 컴파일러 생성 타입
                        string kind = t.IsEnum ? "enum" : t.IsInterface ? "interface" : t.IsValueType ? "struct" : "class";
                        sb.Append($"\n{kind} {t.FullName}");
                        if (t.BaseType != null && t.BaseType != typeof(object) && !t.IsEnum && !t.IsValueType)
                            sb.Append($" : {Nice(t.BaseType)}");
                        sb.AppendLine();

                        try
                        {
                            if (t.IsEnum)
                            {
                                sb.AppendLine("    = " + string.Join(", ", Enum.GetNames(t)));
                                continue;
                            }

                            foreach (var f in t.GetFields(all))
                            {
                                if (f.Name.Contains("<")) continue;
                                sb.AppendLine($"    field {(f.IsStatic ? "static " : "")}{Nice(f.FieldType)} {f.Name}");
                            }
                            foreach (var p in t.GetProperties(all))
                                sb.AppendLine($"    prop  {Nice(p.PropertyType)} {p.Name}");
                            foreach (var m in t.GetMethods(all))
                            {
                                if (m.IsSpecialName || m.Name.Contains("<")) continue;
                                var ps = string.Join(", ", m.GetParameters().Select(p => $"{Nice(p.ParameterType)} {p.Name}"));
                                sb.AppendLine($"    {(m.IsPublic ? "public " : "")}{(m.IsStatic ? "static " : "")}{Nice(m.ReturnType)} {m.Name}({ps})");
                            }
                        }
                        catch (Exception e)
                        {
                            sb.AppendLine("    !! " + e.GetType().Name);
                        }
                    }
                }

                var path = Path.Combine(DumpDir, "types.txt");
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
                log.LogInfo("타입 덤프 저장: " + path);
            }
            catch (Exception e)
            {
                log.LogError("타입 덤프 실패: " + e);
            }
        }

        public static string DumpScene(ManualLogSource log)
        {
            try
            {
                Directory.CreateDirectory(DumpDir);
                var sb = new StringBuilder();
                sb.AppendLine($"# Scene dump ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");

                var roots = new List<GameObject>();
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var s = SceneManager.GetSceneAt(i);
                    if (!s.isLoaded) continue;
                    sb.AppendLine($"\n==== scene: {s.name}");
                    foreach (var go in s.GetRootGameObjects()) Walk(go.transform, 0, sb);
                }

                // DontDestroyOnLoad 씬 (매니저/싱글톤이 주로 여기에 있음)
                var probe = new GameObject("__chzzk_probe");
                UnityEngine.Object.DontDestroyOnLoad(probe);
                var ddol = probe.scene;
                UnityEngine.Object.DestroyImmediate(probe);
                sb.AppendLine("\n==== scene: DontDestroyOnLoad");
                foreach (var go in ddol.GetRootGameObjects())
                    if (go.name != "__chzzk_probe") Walk(go.transform, 0, sb);

                var path = Path.Combine(DumpDir, $"scene_{DateTime.Now:HHmmss}.txt");
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
                log.LogInfo("씬 덤프 저장: " + path);
                return path;
            }
            catch (Exception e)
            {
                log.LogError("씬 덤프 실패: " + e);
                return null;
            }
        }

        private static void Walk(Transform t, int depth, StringBuilder sb)
        {
            // 같은 이름의 형제가 많으면(상품 수천 개 등) 개수만 표시
            sb.Append(' ', depth * 2).Append(t.gameObject.activeInHierarchy ? "" : "(off) ").Append(t.name).Append("  [");
            var comps = t.GetComponents<Component>();
            sb.Append(string.Join(", ", comps.Where(c => c != null && !(c is Transform)).Select(c => c.GetType().Name)));
            sb.AppendLine("]");

            var groups = new Dictionary<string, int>();
            for (int i = 0; i < t.childCount; i++)
            {
                var c = t.GetChild(i);
                var key = c.name;
                groups.TryGetValue(key, out var n);
                groups[key] = n + 1;
                if (n < 3) Walk(c, depth + 1, sb);
            }
            foreach (var g in groups.Where(g => g.Value > 3))
                sb.Append(' ', (depth + 1) * 2).AppendLine($"... '{g.Key}' 외 {g.Value - 3}개 더");
        }

        private static string Nice(Type t)
        {
            if (t == null) return "?";
            if (t.IsGenericType)
            {
                var name = t.Name;
                int tick = name.IndexOf('`');
                if (tick > 0) name = name.Substring(0, tick);
                return $"{name}<{string.Join(", ", t.GetGenericArguments().Select(Nice))}>";
            }
            if (t.IsArray) return Nice(t.GetElementType()) + "[]";
            return t.Name;
        }
    }
}
