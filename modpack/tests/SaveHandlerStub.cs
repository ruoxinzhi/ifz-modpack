namespace Ifz
{
    public static class SaveHandler
    {
        public static string LastMapPlayed = "";
        public static bool NewGameNoSave;
        public static bool MarkedToLoadSave;
        public static bool LoadingData;
        public static string LoadSaveExceptionStackTrace;
        private static string SavesTempPath { get { return System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "TempSaves"); } }
        public static System.Threading.Tasks.Task<bool> SaveGame(object map, string directoryName, string saveName, bool autoSave)
        { return System.Threading.Tasks.Task.FromResult(true); }
        public static void SerializeSaveInfoByDirPath(string dirPath, SaveInfo saveInfo) { }
        public static void Init(object map, object signalBus, object gameCustomize) { }
        public static void MarkLoadingSaveAsFinished(bool printLog = true) { LoadingData = false; }
    }
}

public sealed class SaveInfo { }

public static class DirectoryHelper
{
    public static void MoveDirectory(string sourceDir, string targetDir, bool printDebugLog = true) { }
    public static void DeleteDirectory(string targetDir, bool printDebugLog = true) { }
}

namespace Serialization
{
    public readonly struct OnSavedSignal
    {
        public readonly bool SaveOverriden, Result, AutoSave;
        public readonly SaveInfo SaveInfo;
        public readonly string DirPath;
        public OnSavedSignal(bool saveOverriden, bool result, bool autoSave, SaveInfo saveInfo, string targetSaveFolderPath)
        {
            SaveOverriden = saveOverriden; Result = result; AutoSave = autoSave;
            SaveInfo = saveInfo; DirPath = targetSaveFolderPath;
        }
    }
}
