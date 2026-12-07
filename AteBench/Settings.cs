using System;
using Microsoft.Win32;

namespace AteBench
{
    /// <summary>使用者設定，存在 HKCU\Software\ATE Bench。讀寫失敗時忽略 (設定存不下來不影響使用)。</summary>
    static class Settings
    {
        const string Key = @"Software\ATE Bench";

        public static string Get(string name)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key))
                    return k != null ? k.GetValue(name) as string : null;
            }
            catch (Exception) { return null; }
        }

        public static void Set(string name, string value)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key))
                    k.SetValue(name, value ?? "");
            }
            catch (Exception) { }
        }
    }
}
