using AssetStudio.Addons.CubismLive2D;
using AssetStudio.CustomOptions.Asmo;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static AssetStudio.ImportHelper;

namespace AssetStudio
{
    public class AssetsManager
    {
        public readonly AssetsManagerOptions Options = new AssetsManagerOptions();
        public readonly List<SerializedFile> AssetsFileList = new List<SerializedFile>();

        internal UnityVersion AutoLegacyVersion = null;
        internal Dictionary<string, int> AssetsFileIndexCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        internal ConcurrentDictionary<string, BinaryReader> ResourceFileReaders = new ConcurrentDictionary<string, BinaryReader>(StringComparer.OrdinalIgnoreCase);

        private readonly List<Action<OptionsFile>> optionLoaders = new List<Action<OptionsFile>>();
        private readonly List<string> importFiles = new List<string>();
        private readonly HashSet<ClassIDType> filteredAssetTypesList = new HashSet<ClassIDType>();
        private readonly HashSet<string> importFilesHash = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> noexistFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> assetsFileListHash = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public AssetsManager()
        {
            AddOptionsLoader(Options.LoadGameSpecificOptionsFromFile);
        }

        public void AddOptionsLoader(Action<OptionsFile> loader)
        {
            optionLoaders.Add(loader);
        }

        public void ClearOptionLoaders()
        {
            optionLoaders.Clear();
        }

        public void SetAssetFilter(params ClassIDType[] classIDTypes)
        {
            filteredAssetTypesList.UnionWith(new[]
            {
                ClassIDType.AssetBundle,
                ClassIDType.ResourceManager,
                ClassIDType.GameObject,
                ClassIDType.Transform,
                ClassIDType.RectTransform,
            });

            if (classIDTypes.Contains(ClassIDType.MonoBehaviour))
            {
                filteredAssetTypesList.Add(ClassIDType.MonoScript);
            }
            if (classIDTypes.Contains(ClassIDType.Sprite))
            {
                filteredAssetTypesList.Add(ClassIDType.Texture2D);
                filteredAssetTypesList.Add(ClassIDType.SpriteAtlas);
            }
            if (classIDTypes.Contains(ClassIDType.Animator))
            {
                filteredAssetTypesList.Add(ClassIDType.AnimatorController);
                filteredAssetTypesList.Add(ClassIDType.AnimatorOverrideController);
                filteredAssetTypesList.Add(ClassIDType.Animation);
                filteredAssetTypesList.Add(ClassIDType.AnimationClip);
                filteredAssetTypesList.Add(ClassIDType.Avatar);
                filteredAssetTypesList.Add(ClassIDType.Material);
                filteredAssetTypesList.Add(ClassIDType.MeshFilter);
                filteredAssetTypesList.Add(ClassIDType.MeshRenderer);
                filteredAssetTypesList.Add(ClassIDType.SkinnedMeshRenderer);
            }
            if (classIDTypes.Contains(ClassIDType.AnimatorController))
            {
                filteredAssetTypesList.Add(ClassIDType.Animator);
                filteredAssetTypesList.Add(ClassIDType.AnimatorOverrideController);
            }

            filteredAssetTypesList.UnionWith(classIDTypes);
        }

        public void SetAssetFilter(List<ClassIDType> classIDTypeList)
        {
            SetAssetFilter(classIDTypeList.ToArray());
        }

        public void LoadFilesAndFolders(params string[] paths)
        {
            LoadFilesAndFolders(out _, paths.ToList());
        }

        public void LoadFilesAndFolders(out string parentPath, params string[] paths)
        {
            LoadFilesAndFolders(out parentPath, paths.ToList());
        }

        public void LoadFilesAndFolders(out string parentPath, List<string> pathList)
        {
            var fileList = new List<string>();
            var filesInPath = false;
            parentPath = "";
            foreach (var path in pathList)
            {
                var fullPath = Path.GetFullPath(path);
                if (Directory.Exists(fullPath))
                {
                    var parent = Directory.GetParent(fullPath)?.FullName;
                    if (!filesInPath && (parentPath == "" || parentPath?.Length > parent?.Length))
                    {
                        parentPath = parent;
                    }
                    MergeSplitAssets(fullPath, true);
                    fileList.AddRange(Directory.GetFiles(fullPath, "*.*", SearchOption.AllDirectories));
                }
                else if (File.Exists(fullPath))
                {
                    parentPath = Path.GetDirectoryName(fullPath);
                    fileList.Add(fullPath);
                    filesInPath = true;
                }
            }
            if (filesInPath)
            {
                MergeSplitAssets(parentPath);
            }
            LoadOptionFiles(fileList);
            
            var toReadFile = ProcessingSplitFiles(fileList);
            fileList.Clear();
            pathList.Clear();

            Load(toReadFile);
        }

        private void Load(string[] files)
        {
            foreach (var file in files)
            {
                importFiles.Add(file);
                importFilesHash.Add(Path.GetFileName(file));
            }

            Progress.Reset();
            //use a for loop because list size can change
            for (var i = 0; i < importFiles.Count; i++)
            {
                if (LoadFile(importFiles[i]))
                {
                    Progress.Report(i + 1, importFiles.Count);
                }
                else
                {
                    break;
                }
            }

            importFiles.Clear();
            importFilesHash.Clear();
            noexistFiles.Clear();
            assetsFileListHash.Clear();
            if (AssetsFileList.Count == 0)
                return;

            ReadAssets();
            ProcessAssets();
        }

        private static readonly byte[] cnAnsudaKey1 =
        {
            0x6D, 0xD4, 0x01, 0x09, 0x4E, 0x1B, 0xBB, 0x09, 0x01, 0x5C, 0x4F, 0x5D, 0x13, 0x65, 0x31, 0xDE, 0x6F,
            0x0B, 0x16, 0x21, 0x2C, 0x59, 0x80, 0x95, 0x96, 0xAC, 0x79, 0x7F, 0x13
        };
        private static readonly byte[] cnAnsudaKey2 =
        {
            0x0E, 0x6A, 0x7C, 0x76, 0xBB, 0xD5, 0x68, 0x24, 0xC9, 0xEE, 0xFD, 0x50, 0xF0, 0x07, 0xA7, 0x06, 0x55,
            0xB1, 0x85, 0x28, 0x1D, 0xA2, 0xD7, 0x91, 0xA1, 0xF6, 0x70, 0x97, 0x08, 0x58, 0x75, 0x0E
        };
        private static readonly byte[] cnAnsudaKey3 =
        {
            0xF7, 0x8A, 0x4C, 0xF1, 0xB4, 0x4F, 0x61, 0x4A, 0x16, 0x2C, 0x35, 0x4A, 0xAE, 0xB8, 0x23, 0x85
        };
        private static readonly byte[] cnAnsudaUnityMagic = { 0x55, 0x6E, 0x69, 0x74, 0x79 };  // "Unity"
        private static readonly byte[] cnAnsudaTuanjieMagic = { 0x54, 0x75, 0x61, 0x6E, 0x6A, 0x69, 0x65 };  // "Tuanjie"
        private const int cnAnsudaProbeLength = 48;

        private bool LoadFile(string fullName)
        {
            var reader = new FileReader(fullName);
            if (reader.FileType == FileType.ResourceFile && TryDecryptCNAnsuda(reader, out var decryptedStream))
            {
                reader.Dispose();
                reader = new FileReader(fullName, decryptedStream);
            }
            return LoadFile(reader);
        }

        // Files encrypted by the CN "Ansuda" scheme have no recognizable header.
        // Decrypt a header-sized probe first and decrypt the whole file only when the result looks valid.
        private static bool TryDecryptCNAnsuda(FileReader reader, out Stream stream)
        {
            stream = null;
            var fileSize = reader.BaseStream.Length;
            if (fileSize > int.MaxValue)
            {
                return false;
            }

            var probe = new byte[(int)Math.Min(fileSize, cnAnsudaProbeLength)];
            reader.Position = 0;
            if (!TryReadExactly(reader, probe))
            {
                return false;
            }

            DecryptCNAnsuda(probe, 0, probe.Length, fileSize);
            if (!IsDecryptedFileHeader(probe.AsSpan(), fileSize))
            {
                return false;
            }

            var data = new byte[(int)fileSize];
            reader.Position = 0;
            if (!TryReadExactly(reader, data))
            {
                return false;
            }

            DecryptCNAnsuda(data, 0, data.Length, fileSize);
            stream = new MemoryStream(data, 0, data.Length, false);
            return true;
        }

        private static bool TryReadExactly(BinaryReader reader, byte[] buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var count = reader.Read(buffer, read, buffer.Length - read);
                if (count <= 0)
                {
                    return false;
                }
                read += count;
            }
            return true;
        }

        private static bool IsDecryptedFileHeader(ReadOnlySpan<byte> header, long fileSize)
        {
            if (header.Length >= cnAnsudaUnityMagic.Length && header.Slice(0, cnAnsudaUnityMagic.Length).SequenceEqual(cnAnsudaUnityMagic))
            {
                return true;
            }
            if (header.Length >= cnAnsudaTuanjieMagic.Length && header.Slice(0, cnAnsudaTuanjieMagic.Length).SequenceEqual(cnAnsudaTuanjieMagic))
            {
                return true;
            }
            return FileReader.IsSerializedFileHeader(header, fileSize);
        }

        // The cipher is a per-byte XOR over keys selected by the index of the block of `blockSize` bytes the byte belongs to.
        private static void DecryptCNAnsuda(byte[] data, int offset, int count, long fileSize)
        {
            var blockSize = (int)(fileSize % 3) + 1;
            var addend = (int)(fileSize % 7);
            var mask = (int)(fileSize % 7) + ~(int)(fileSize % 3) + cnAnsudaKey2.Length;

            for (var i = 0; i < count; i++)
            {
                var index = offset + i;
                var group = index / blockSize;
                var value = mask ^ cnAnsudaKey3[group % cnAnsudaKey3.Length] ^ data[index] ^ cnAnsudaKey2[group % cnAnsudaKey2.Length];
                data[index] = unchecked((byte)(cnAnsudaKey1[group % cnAnsudaKey1.Length] ^ (byte)(value + addend)));
            }
        }

        private bool LoadFile(FileReader reader, bool fromZip = false)
        {
            if (reader == null)
                return false;

            switch (reader.FileType)
            {
                case FileType.AssetsFile:
                    return LoadAssetsFile(reader, fromZip);
                case FileType.BundleFile:
                    return LoadBundleFile(reader);
                case FileType.WebFile:
                    LoadWebFile(reader);
                    break;
                case FileType.GZipFile:
                    LoadFile(DecompressGZip(reader));
                    break;
                case FileType.BrotliFile:
                    LoadFile(DecompressBrotli(reader));
                    break;
                case FileType.ZipFile:
                    LoadZipFile(reader);
                    break;
                case FileType.ResourceFile when !fromZip:
                    reader.Dispose();
                    break;
            }
            return true;
        }

        private bool LoadAssetsFile(FileReader reader, bool fromZip)
        {
            if (!assetsFileListHash.Contains(reader.FileName))
            {
                Logger.Info($"Loading \"{reader.FullPath}\"");
                try
                {
                    var assetsFile = new SerializedFile(reader, this);
                    var dirName = Path.GetDirectoryName(reader.FullPath);
                    CheckStrippedVersion(assetsFile);
                    AssetsFileList.Add(assetsFile);
                    assetsFileListHash.Add(assetsFile.fileName);
                    if (fromZip)
                        return true;

                    DirectoryInfo dirInfo = null;
                    FileInfo[] fileInfoArray = null;
                    foreach (var sharedFile in assetsFile.m_Externals)
                    {
                        var sharedFileName = sharedFile.fileName;

                        if (!importFilesHash.Contains(sharedFileName))
                        {
                            var sharedFilePath = Path.Combine(dirName, sharedFileName);
                            if (!noexistFiles.Contains(sharedFilePath))
                            {
                                var isFileExist = File.Exists(sharedFilePath);
                                if (!isFileExist)
                                {
                                    dirInfo = dirInfo ?? new DirectoryInfo(dirName);
                                    fileInfoArray = fileInfoArray ?? dirInfo.GetFiles("*.*", SearchOption.AllDirectories);

                                    var fileInfo = fileInfoArray.FirstOrDefault(x => x.Name == sharedFileName);
                                    if (fileInfo != null)
                                    {
                                        sharedFilePath = fileInfo.FullName;
                                        isFileExist = true;
                                    }
                                }
                                if (isFileExist)
                                {
                                    importFiles.Add(sharedFilePath);
                                    importFilesHash.Add(sharedFileName);
                                }
                                else
                                {
                                    noexistFiles.Add(sharedFilePath);
                                    Logger.Warning($"Dependency wasn't found: {sharedFilePath}");
                                }
                            }
                        }
                    }
                }
                catch (NotSupportedException e)
                {
                    Logger.Error(e.Message);
                    reader.Dispose();
                    return false;
                }
                catch (Exception e)
                {
                    Logger.Warning($"Failed to read assets file \"{reader.FullPath}\"\n{e}");
                    reader.Dispose();
                }
            }
            else
            {
                Logger.Info($"Skipping \"{reader.FullPath}\"");
                reader.Dispose();
            }
            return true;
        }

        private bool LoadAssetsFromMemory(FileReader reader, string originalPath, UnityVersion assetBundleUnityVer = null)
        {
            if (!assetsFileListHash.Contains(reader.FileName))
            {
                try
                {
                    var assetsFile = new SerializedFile(reader, this);
                    assetsFile.originalPath = originalPath;
                    if (assetBundleUnityVer != null && assetsFile.header.m_Version < SerializedFileFormatVersion.Unknown_7)
                    {
                        assetsFile.version = assetBundleUnityVer;
                    }
                    CheckStrippedVersion(assetsFile, assetBundleUnityVer);
                    AssetsFileList.Add(assetsFile);
                    assetsFileListHash.Add(assetsFile.fileName);
                }
                catch (NotSupportedException e)
                {
                    Logger.Error(e.Message);
                    reader.Dispose();
                    return false;
                }
                catch (Exception e)
                {
                    Logger.Warning($"Failed to read assets file \"{reader.FullPath}\" from {Path.GetFileName(originalPath)}\n{e}");
                    ResourceFileReaders.TryAdd(reader.FileName, reader);
                }
            }
            else
            {
                Logger.Info($"Skipping \"{originalPath}\" ({reader.FileName})");
            }
            return true;
        }

        private bool LoadBundleFile(FileReader reader, string originalPath = null)
        {
            Logger.Info($"Loading \"{reader.FullPath}\"");
            Logger.Debug($"Bundle offset: {reader.Position}");
            var bundleStream = new OffsetStream(reader);
            var bundleReader = new FileReader(reader.FullPath, bundleStream);
            var isLoaded = false;
            
            try
            {
                var bundleFile = new BundleFile(bundleReader, Options);
                isLoaded = LoadBundleFiles(bundleReader, bundleFile, originalPath);
                if (!isLoaded)
                    return false;

                while (bundleFile.IsDataAfterBundle && isLoaded)
                {
                    bundleStream.Offset = reader.Position;
                    bundleReader = new FileReader($"{reader.FullPath}_0x{bundleStream.Offset:X}", bundleStream);
                    if (bundleReader.FileType != FileType.BundleFile)
                    {
                        Logger.Warning("Unknown data was detected after the end of the bundle.");
                        break;
                    }
                    if (bundleReader.Position > 0)
                    {
                        bundleStream.Offset += bundleReader.Position;
                        bundleReader.FullPath = $"{reader.FullPath}_0x{bundleStream.Offset:X}";
                        bundleReader.FileName = $"{reader.FileName}_0x{bundleStream.Offset:X}";
                    }
                    Logger.Info($"[MultiBundle] Loading \"{reader.FileName}\" from offset: 0x{bundleStream.Offset:X}");
                    bundleFile = new BundleFile(bundleReader, Options, isMultiBundle: true);
                    isLoaded = LoadBundleFiles(bundleReader, bundleFile, originalPath ?? reader.FullPath);
                }
                return isLoaded;
            }
            catch (NotSupportedException e)
            {
                Logger.Error(e.Message);
                return false;
            }
            catch (Exception e)
            {
                var str = $"Error while reading bundle file \"{bundleReader.FullPath}\"";
                if (originalPath != null)
                {
                    str += $" from {Path.GetFileName(originalPath)}";
                }
                Logger.Warning($"{str}\n{e}");
                return true;
            }
            finally
            {
                if (!isLoaded)
                    bundleReader.Dispose();
            }
        }

        private bool LoadBundleFiles(FileReader reader, BundleFile bundleFile, string originalPath = null)
        {
            foreach (var file in bundleFile.FileList)
            {
                if (file.stream == null)
                    continue;
                file.stream.Position = 0; //go to file offset
                var dummyPath = Path.Combine(Path.GetDirectoryName(reader.FullPath), file.fileName);
                var subReader = new FileReader(dummyPath, file.stream);
                if (subReader.FileType == FileType.AssetsFile)
                {
                    if (!LoadAssetsFromMemory(subReader, originalPath ?? reader.FullPath, bundleFile.m_Header.unityRevision))
                        return false;
                }
                else
                {
                    ResourceFileReaders.TryAdd(file.fileName, subReader);
                }
            }
            return true;
        }

        private void LoadWebFile(FileReader reader)
        {
            Logger.Info($"Loading \"{reader.FullPath}\"");
            try
            {
                var webFile = new WebFile(reader);
                foreach (var file in webFile.FileList)
                {
                    var dummyPath = Path.Combine(Path.GetDirectoryName(reader.FullPath), file.fileName);
                    var subReader = new FileReader(dummyPath, file.stream);
                    switch (subReader.FileType)
                    {
                        case FileType.AssetsFile:
                            LoadAssetsFromMemory(subReader, reader.FullPath);
                            break;
                        case FileType.BundleFile:
                            LoadBundleFile(subReader, reader.FullPath);
                            break;
                        case FileType.WebFile:
                            LoadWebFile(subReader);
                            break;
                        case FileType.ResourceFile:
                            ResourceFileReaders.TryAdd(file.fileName, subReader);
                            break;
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Error($"Error while reading web file \"{reader.FullPath}\"", e);
            }
            finally
            {
                reader.Dispose();
            }
        }

        private void LoadZipFile(FileReader reader)
        {
            Logger.Info("Reading " + reader.FileName);
            try
            {
                using (ZipArchive archive = new ZipArchive(reader.BaseStream, ZipArchiveMode.Read))
                {
                    List<string> splitFiles = new List<string>();
                    // register all files before parsing the assets so that the external references can be found
                    // and find split files
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        if (entry.Name.Contains(".split"))
                        {
                            string baseName = Path.GetFileNameWithoutExtension(entry.Name);
                            string basePath = Path.Combine(Path.GetDirectoryName(entry.FullName), baseName);
                            if (!splitFiles.Contains(basePath))
                            {
                                splitFiles.Add(basePath);
                                importFilesHash.Add(baseName);
                            }
                        }
                        else
                        {
                            importFilesHash.Add(entry.Name);
                        }
                    }

                    // merge split files and load the result
                    for (var i = 0; i < splitFiles.Count; i++)
                    {
                        var basePath = splitFiles[i].Replace("\\", "/");
                        try
                        {
                            Stream splitStream = new MemoryStream();
                            var j = 0;
                            while (true)
                            {
                                string path = $"{basePath}.split{j++}";
                                ZipArchiveEntry entry = archive.GetEntry(path);
                                if (entry == null)
                                    break;
                                using (Stream entryStream = entry.Open())
                                {
                                    entryStream.CopyTo(splitStream);
                                }
                            }
                            splitStream.Seek(0, SeekOrigin.Begin);
                            FileReader entryReader = new FileReader(basePath, splitStream);
                            if (!LoadFile(entryReader, fromZip: true))
                                break;
                        }
                        catch (Exception e)
                        {
                            Logger.Warning($"Error while reading zip split file \"{basePath}\"\n{e}");
                        }
                    }

                    // load all entries
                    var progressCount = archive.Entries.Count;
                    int k = 0;
                    Progress.Reset();
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        if (entry.Length == 0)
                            continue;
                        try
                        {
                            string dummyPath = Path.Combine(Path.GetDirectoryName(reader.FullPath), reader.FileName, entry.FullName);
                            // create a new stream
                            // - to store the deflated stream in
                            // - to keep the data for later extraction
                            Stream streamReader = new MemoryStream();
                            using (Stream entryStream = entry.Open())
                            {
                                entryStream.CopyTo(streamReader);
                            }
                            streamReader.Position = 0;

                            FileReader entryReader = new FileReader(dummyPath, streamReader);
                            if (!LoadFile(entryReader, fromZip: true))
                                break;

                            if (entryReader.FileType == FileType.ResourceFile)
                            {
                                entryReader.Position = 0;
                                ResourceFileReaders.TryAdd(entry.Name, entryReader);
                            }
                            Progress.Report(++k, progressCount);
                        }
                        catch (Exception e)
                        {
                            Logger.Warning($"Error while reading zip entry \"{entry.FullName}\"\n{e}");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Error($"Error while reading zip file {reader.FileName}", e);
            }
            finally
            {
                reader.Dispose();
            }
        }

        public void LoadOptionFiles(List<string> pathList)
        {
            if (pathList.Count == 0)
                return;

            var optionFileIndexes = new List<int>();
            for (var i = 0; i < pathList.Count; i++)
            {
                var path = pathList[i];
                if (!path.EndsWith(OptionsFile.Extension, StringComparison.OrdinalIgnoreCase))
                    continue;

                optionFileIndexes.Add(i);
                var optionsFile = LoadOptionsFile(new FileReader(path));
                if (optionsFile == null)
                    continue;

                foreach (var optionsLoader in optionLoaders)
                {
                    optionsLoader(optionsFile);
                }
            }

            for (var i = 0; i < optionFileIndexes.Count; i++)
            {
                pathList.RemoveAt(optionFileIndexes[i] - i);
            }
        }

        private static OptionsFile LoadOptionsFile(FileReader reader)
        {
            Logger.Info($"Loading options file \"{reader.FullPath}\"");
            try
            {
                return new OptionsFile(reader);
            }
            catch (Exception e)
            {
                Logger.Warning($"Error while loading options file \"{reader.FullPath}\"\n{e}");
                return null;
            }
            finally
            {
                reader.Dispose();
            }
        }

        private void CheckStrippedVersion(SerializedFile assetsFile, UnityVersion bundleUnityVer = null)
        {
            if (assetsFile.version.IsStripped && Options.GameSpecific.CustomUnityVersion == null)
            {
                var msg = "The asset's Unity version has been stripped, please set the version in the options.";
                if (bundleUnityVer != null && !bundleUnityVer.IsStripped)
                    msg += $"\n\nAssumed Unity version based on asset bundle: {bundleUnityVer}";
                throw new NotSupportedException(msg);
            }
            if (Options.GameSpecific.CustomUnityVersion != null)
            {
                assetsFile.version = Options.GameSpecific.CustomUnityVersion;
            }
        }

        public void Clear()
        {
            foreach (var assetsFile in AssetsFileList)
            {
                assetsFile.Objects.Clear();
                assetsFile.reader.Close();
            }
            AssetsFileList.Clear();

            foreach (var resourceFileReader in ResourceFileReaders)
            {
                resourceFileReader.Value.Close();
            }
            ResourceFileReaders.Clear();

            AssetsFileIndexCache.Clear();
        }

        private void ReadAssets()
        {
            var serializedVer = AssetsFileList[0].header.m_Version;
            switch (serializedVer)
            {
                case SerializedFileFormatVersion.Unknown_5:
                case SerializedFileFormatVersion.Unknown_6:
                    if (AutoLegacyVersion == null && Options.GameSpecific.CustomUnityVersion == null)
                    {
                        var versions = serializedVer == SerializedFileFormatVersion.Unknown_6
                            ? "'2.1.0f1', '2.5.0f1', '2.6.0f1'"
                            : "'1.2.0f1', '1.6.0f1', '2.0.0f1'";
                        Logger.Warning(
                            "\nUnable to detect legacy Unity version automatically\n" +
                            "If the assets load with errors try to specify one of the following Unity versions\n" +
                            $"Possible versions: {versions}");
                    }
                    break;
            }
            Logger.Info("Read assets...");

            var jsonOptions = new JsonSerializerOptions
            {
                Converters = { new JsonConverterHelper.ByteArrayConverter(), new JsonConverterHelper.PPtrConverter(), new JsonConverterHelper.KVPConverter() },
                NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
                PropertyNameCaseInsensitive = true,
                IncludeFields = true,
            };

            var progressCount = AssetsFileList.Sum(x => x.m_Objects.Count);
            var i = 0;
            Progress.Reset();
            foreach (var assetsFile in AssetsFileList)
            {
                if (AutoLegacyVersion != null && Options.GameSpecific.CustomUnityVersion == null)
                {
                    assetsFile.version = AutoLegacyVersion;
                }

                JsonConverterHelper.AssetsFile = assetsFile;
                foreach (var objectInfo in assetsFile.m_Objects)
                {
                    var objectReader = new ObjectReader(assetsFile.reader, assetsFile, objectInfo);
                    if (filteredAssetTypesList.Count > 0 && !filteredAssetTypesList.Contains(objectReader.type))
                    {
                        continue;
                    }
                    try
                    {
                        Object obj = null;
                        var parseByTypeTree = objectReader.serializedType?.m_Type != null && Options.ParseByTypeTree;
                        switch (objectReader.type)
                        {
                            case ClassIDType.Animation:
                                obj = new Animation(objectReader);
                                break;
                            case ClassIDType.AnimationClip when objectReader.version >= (1, 5):
                                obj = parseByTypeTree
                                    ? new AnimationClip(objectReader, jsonOptions, objectInfo)
                                    : new AnimationClip(objectReader);
                                break;
                            case ClassIDType.Animator:
                                obj = new Animator(objectReader);
                                break;
                            case ClassIDType.AnimatorController when objectReader.version >= (1, 5):
                                obj = new AnimatorController(objectReader);
                                break;
                            case ClassIDType.AnimatorOverrideController:
                                obj = new AnimatorOverrideController(objectReader);
                                break;
                            case ClassIDType.AssetBundle:
                                obj = new AssetBundle(objectReader);
                                break;
                            case ClassIDType.AssetBundleManifest:
                                obj = new AssetBundleManifest(objectReader);
                                break;
                            case ClassIDType.AudioClip:
                                obj = new AudioClip(objectReader);
                                break;
                            case ClassIDType.Avatar:
                                obj = new Avatar(objectReader);
                                break;
                            case ClassIDType.BuildSettings:
                                obj = new BuildSettings(objectReader);
                                break;
                            case ClassIDType.Font when objectReader.version >= 3:
                                obj = new Font(objectReader);
                                break;
                            case ClassIDType.GameObject:
                                obj = new GameObject(objectReader);
                                break;
                            case ClassIDType.Material:
                                obj = parseByTypeTree
                                    ? new Material(objectReader, jsonOptions)
                                    : new Material(objectReader);
                                break;
                            case ClassIDType.Mesh:
                                obj = new Mesh(objectReader);
                                break;
                            case ClassIDType.MeshFilter:
                                obj = new MeshFilter(objectReader);
                                break;
                            case ClassIDType.MeshRenderer:
                                obj = parseByTypeTree
                                    ? new MeshRenderer(objectReader, jsonOptions)
                                    : new MeshRenderer(objectReader);
                                break;
                            case ClassIDType.MonoBehaviour:
                                obj = new MonoBehaviour(objectReader);
                                break;
                            case ClassIDType.MonoScript:
                                obj = new MonoScript(objectReader);
                                break;
                            case ClassIDType.MovieTexture when objectReader.version >= 2:
                                obj = new MovieTexture(objectReader);
                                break;
                            case ClassIDType.PlayerSettings:
                                obj = new PlayerSettings(objectReader);
                                break;
                            case ClassIDType.BuildProfilePlayerSettings: //from 6000.7
                                obj = new BuildProfilePlayerSettings(objectReader);
                                break;
                            case ClassIDType.PreloadData when objectReader.version >= (2, 5):
                                obj = new PreloadData(objectReader);
                                break;
                            case ClassIDType.RectTransform:
                                obj = new RectTransform(objectReader);
                                break;
                            case ClassIDType.Shader when objectReader.version < 2021:
                                obj = new Shader(objectReader);
                                break;
                            case ClassIDType.SkinnedMeshRenderer when parseByTypeTree:
                                obj = new SkinnedMeshRenderer(objectReader, jsonOptions);
                                break;
                            case ClassIDType.SkinnedMeshRenderer:
                                obj = objectReader.version < (2, 1)
                                    ? new SkinnedMeshFilter(objectReader).ToSkinnedMeshRenderer()
                                    : new SkinnedMeshRenderer(objectReader);
                                break;
                            case ClassIDType.Sprite:
                                obj = new Sprite(objectReader);
                                break;
                            case ClassIDType.SpriteAtlas:
                                obj = new SpriteAtlas(objectReader);
                                break;
                            case ClassIDType.TextAsset:
                                obj = new TextAsset(objectReader);
                                break;
                            case ClassIDType.Texture2D:
                                obj = parseByTypeTree
                                    ? new Texture2D(objectReader, jsonOptions)
                                    : new Texture2D(objectReader);
                                break;
                            case ClassIDType.Texture2DArray:
                                obj = parseByTypeTree
                                    ? new Texture2DArray(objectReader, jsonOptions)
                                    : new Texture2DArray(objectReader);
                                break;
                            case ClassIDType.Transform:
                                obj = new Transform(objectReader);
                                break;
                            case ClassIDType.VideoClip:
                                obj = new VideoClip(objectReader);
                                break;
                            case ClassIDType.ResourceManager:
                                obj = new ResourceManager(objectReader);
                                break;
                            default:
                                obj = new Object(objectReader);
                                break;
                        }
                        if (obj != null)
                        {
                            assetsFile.AddObject(obj);
                        }
                    }
                    catch (Exception e)
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine("Unable to load object")
                            .AppendLine($"Assets {assetsFile.fileName}")
                            .AppendLine($"Path {assetsFile.originalPath}")
                            .AppendLine($"Type {objectReader.type}")
                            .AppendLine($"PathID {objectInfo.m_PathID}")
                            .Append(e);
                        Logger.Warning(sb.ToString());
                    }

                    Progress.Report(++i, progressCount);
                }
            }

            AutoLegacyVersion = null;
        }

        private void ProcessAssets()
        {
            Logger.Info("Process assets...");

            foreach (var assetsFile in AssetsFileList)
            {
                foreach (var obj in assetsFile.Objects)
                {
                    if (obj is GameObject m_GameObject)
                    {
                        foreach (var pptr in m_GameObject.m_Components)
                        {
                            if (pptr.TryGet(out var m_Component))
                            {
                                switch (m_Component)
                                {
                                    case Transform m_Transform:
                                        m_GameObject.m_Transform = m_Transform;
                                        break;
                                    case MeshRenderer m_MeshRenderer:
                                        m_GameObject.m_MeshRenderer = m_MeshRenderer;
                                        break;
                                    case MeshFilter m_MeshFilter:
                                        m_GameObject.m_MeshFilter = m_MeshFilter;
                                        break;
                                    case SkinnedMeshRenderer m_SkinnedMeshRenderer:
                                        m_GameObject.m_SkinnedMeshRenderer = m_SkinnedMeshRenderer;
                                        break;
                                    case Animator m_Animator:
                                        m_GameObject.m_Animator = m_Animator;
                                        break;
                                    case Animation m_Animation:
                                        m_GameObject.m_Animation = m_Animation;
                                        break;
                                    case MonoBehaviour m_MonoBehaviour:
                                        if (m_MonoBehaviour.m_Script.TryGet(out var m_Script))
                                        {
                                            switch (m_Script.m_ClassName)
                                            {
                                                case "CubismModel":
                                                    if (m_GameObject.m_Transform == null)
                                                        break;
                                                    m_GameObject.CubismModel = new CubismModel(m_GameObject)
                                                    {
                                                        CubismModelMono = m_MonoBehaviour
                                                    };
                                                    break;
                                                case "CubismPhysicsController":
                                                    if (m_GameObject.CubismModel != null)
                                                        m_GameObject.CubismModel.PhysicsController = m_MonoBehaviour;
                                                    break;
                                                case "CubismFadeController":
                                                    if (m_GameObject.CubismModel != null)
                                                        m_GameObject.CubismModel.FadeController = m_MonoBehaviour;
                                                    break;
                                                case "CubismExpressionController":
                                                    if (m_GameObject.CubismModel != null)
                                                        m_GameObject.CubismModel.ExpressionController = m_MonoBehaviour;
                                                    break;
                                            }
                                        }
                                        else if (CubismHelpers.TryGetCubismMonoBehaviourType(m_MonoBehaviour, out var type))
                                        {
                                            switch (type)
                                            {
                                                case CubismHelpers.CubismMonoBehaviourType.ModelPPtr:
                                                    if (m_GameObject.m_Transform == null)
                                                        break;
                                                    m_GameObject.CubismModel = new CubismModel(m_GameObject)
                                                    {
                                                        CubismModelMono = m_MonoBehaviour
                                                    };
                                                    break;
                                                case CubismHelpers.CubismMonoBehaviourType.Physics:
                                                    if (m_GameObject.CubismModel != null)
                                                        m_GameObject.CubismModel.PhysicsController = m_MonoBehaviour;
                                                    break;
                                                case CubismHelpers.CubismMonoBehaviourType.FadeController:
                                                    if (m_GameObject.CubismModel != null)
                                                        m_GameObject.CubismModel.FadeController = m_MonoBehaviour;
                                                    break;
                                                case CubismHelpers.CubismMonoBehaviourType.ExpressionController:
                                                    if (m_GameObject.CubismModel != null)
                                                        m_GameObject.CubismModel.ExpressionController = m_MonoBehaviour;
                                                    break;
                                            }
                                        }
                                        break;
                                }
                            }
                        }
                    }
                    else if (obj is SpriteAtlas m_SpriteAtlas)
                    {
                        foreach (var m_PackedSprite in m_SpriteAtlas.m_PackedSprites)
                        {
                            if (m_PackedSprite.TryGet(out var m_Sprite))
                            {
                                if (m_Sprite.m_SpriteAtlas.IsNull)
                                {
                                    m_Sprite.m_SpriteAtlas.Set(m_SpriteAtlas);
                                }
                                else if (m_Sprite.m_SpriteAtlas.TryGet(out var m_SpriteAtlasOld))
                                {
                                    if (m_SpriteAtlasOld.m_IsVariant)
                                    {
                                        m_Sprite.m_SpriteAtlas.Set(m_SpriteAtlas);
                                    }
                                }
                                else
                                {
                                    Logger.Debug($"\"{m_Sprite.m_Name}\": The actual SpriteAtlas PathID \"{m_SpriteAtlas.m_PathID}\" does not match the specified one \"{m_Sprite.m_SpriteAtlas.m_PathID}\".");
                                    m_Sprite.m_SpriteAtlas.Set(m_SpriteAtlas);
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
