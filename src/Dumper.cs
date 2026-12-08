using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ChaosDonation
{
    /// <summary>
    /// F8 (또는 http://127.0.0.1:8765/dump) → BepInEx/ChaosDonation_dump.txt
    /// 플레이어·카메라·조준한 물건의 구조와 게임 코드의 클래스/함수 목록을 저장합니다.
    /// 이 파일을 보내 주면 청소 요정·오토파일럿·매장 초기화 등을 게임 함수로 구현할 수 있습니다.
    /// 팁: 상품을 하나 바라보면서 F8, 상품을 손에 든 상태에서 한 번 더 F8.
    /// </summary>
    internal static class Dumper
    {
        const BindingFlags AllInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        const BindingFlags AllDecl = AllInst | BindingFlags.Static;

        public static void Dump(GameRefs refs)
        {
            var sb = new StringBuilder();
            sb.AppendLine("ChaosDonation dump  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("Unity " + Application.unityVersion + "  /  scene: " + SceneManager.GetActiveScene().name);
            sb.AppendLine("상품 인식 방식: " + refs.ProductMode + "  /  상품 수: " + refs.Products().Count);
            sb.AppendLine();

            var player = refs.Player;
            sb.AppendLine("==================== 플레이어: " + GetPath(player));
            if (player != null) DumpTree(sb, player, 0, 3);

            var cam = refs.Cam;
            sb.AppendLine();
            sb.AppendLine("==================== 카메라: " + (cam != null ? GetPath(cam.transform) : "없음"));
            if (cam != null) DumpTree(sb, cam.transform, 0, 4);

            if (cam != null)
            {
                var hits = Physics.RaycastAll(cam.transform.position, cam.transform.forward, 8f)
                                  .OrderBy(h => h.distance).Take(3).ToArray();
                foreach (var h in hits)
                {
                    sb.AppendLine();
                    sb.AppendLine($"==================== 조준 대상 ({h.distance:0.0}m): " + GetPath(h.transform));
                    for (var t = h.transform; t != null; t = t.parent) DumpNode(sb, t, 1, true);
                }
            }

            sb.AppendLine();
            sb.AppendLine("==================== 물리 물체에 붙은 컴포넌트 통계 (상위 40)");
            var counts = new Dictionary<string, int>();
            foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
                foreach (var mb in rb.GetComponents<MonoBehaviour>())
                    if (mb != null)
                    {
                        var n = mb.GetType().Name;
                        counts[n] = counts.TryGetValue(n, out var c) ? c + 1 : 1;
                    }
            foreach (var kv in counts.OrderByDescending(k => k.Value).Take(40))
                sb.AppendLine($"  {kv.Value,6}  {kv.Key}");

            sb.AppendLine();
            sb.AppendLine("==================== 게임 코드 (Assembly-CSharp) 클래스와 함수");
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!asm.GetName().Name.StartsWith("Assembly-CSharp")) continue;
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }

                foreach (var t in types.OrderBy(t => t.FullName))
                {
                    if (t.Name.Contains("<")) continue; // 컴파일러가 만든 숨은 클래스
                    string kind = typeof(MonoBehaviour).IsAssignableFrom(t) ? "MB" : (t.IsEnum ? "enum" : "class");
                    sb.AppendLine($"[{kind}] {t.FullName} : {t.BaseType?.Name}");
                    try
                    {
                        if (t.IsEnum)
                        {
                            sb.AppendLine("    = " + string.Join(", ", Enum.GetNames(t)));
                            continue;
                        }
                        var fields = t.GetFields(AllDecl).Where(f => !f.Name.Contains("<"))
                                      .Select(f => (f.IsStatic ? "static " : "") + Short(f.FieldType) + " " + f.Name);
                        var methods = t.GetMethods(AllDecl).Where(m => !m.IsSpecialName && !m.Name.Contains("<"))
                                       .Select(m => m.Name + "(" + string.Join(",", m.GetParameters().Select(p => Short(p.ParameterType))) + ")");
                        var fl = string.Join("; ", fields);
                        var ml = string.Join("; ", methods);
                        if (fl.Length > 0) sb.AppendLine("    F: " + fl);
                        if (ml.Length > 0) sb.AppendLine("    M: " + ml);
                    }
                    catch (Exception e) { sb.AppendLine("    (읽기 실패: " + e.GetType().Name + ")"); }
                }
            }

            string file = Path.Combine(Paths.BepInExRootPath, "ChaosDonation_dump.txt");
            File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
            Plugin.Log.LogInfo("[ChaosDonation] 덤프 저장: " + file);
        }

        static string Short(Type t)
        {
            if (t == null) return "?";
            if (!t.IsGenericType) return t.Name;
            return t.Name.Split('`')[0] + "<" + string.Join(",", t.GetGenericArguments().Select(Short)) + ">";
        }

        static string GetPath(Transform t)
        {
            if (t == null) return "없음";
            var parts = new List<string>();
            for (var x = t; x != null; x = x.parent) parts.Insert(0, x.name);
            return string.Join("/", parts);
        }

        static void DumpTree(StringBuilder sb, Transform t, int depth, int maxDepth)
        {
            DumpNode(sb, t, depth, depth <= 1);
            if (depth >= maxDepth) return;
            for (int i = 0; i < t.childCount && i < 40; i++) DumpTree(sb, t.GetChild(i), depth + 1, maxDepth);
        }

        static void DumpNode(StringBuilder sb, Transform t, int depth, bool withFields)
        {
            string ind = new string(' ', depth * 2);
            var comps = t.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name);
            sb.AppendLine($"{ind}- {t.name}  [{string.Join(", ", comps)}]");
            if (!withFields) return;

            foreach (var mb in t.GetComponents<MonoBehaviour>())
            {
                if (mb == null) continue;
                var asm = mb.GetType().Assembly.GetName().Name;
                if (asm.StartsWith("UnityEngine") || asm.StartsWith("Unity.")) continue;
                int n = 0;
                for (var ty = mb.GetType(); ty != null && ty != typeof(MonoBehaviour) && n < 60; ty = ty.BaseType)
                {
                    foreach (var f in ty.GetFields(AllInst))
                    {
                        if (n++ >= 60) break;
                        var ft = f.FieldType;
                        if (!(ft.IsPrimitive || ft == typeof(string) || ft.IsEnum || ft == typeof(Vector3) ||
                              typeof(UnityEngine.Object).IsAssignableFrom(ft))) continue;
                        object v;
                        try { v = f.GetValue(mb); } catch { v = "?"; }
                        if (v is UnityEngine.Object uo) v = uo != null ? uo.name + " (" + uo.GetType().Name + ")" : "null";
                        sb.AppendLine($"{ind}    {mb.GetType().Name}.{f.Name} = {v}");
                    }
                }
            }
        }
    }
}
