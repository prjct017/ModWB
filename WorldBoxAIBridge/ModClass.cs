using NeoModLoader.api;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;

namespace WorldBoxAIBridge
{
    /// <summary>
    /// WorldBox AI Gods Bridge v1.1.0.
    /// Reads live world data on Unity's main thread and executes a small allow-list
    /// of AI commands on the same thread. Network work stays on a background thread.
    /// </summary>
    public class ModClass : BasicMod<ModClass>
    {
        private const string BridgeBaseUrl = "http://127.0.0.1:8765";
        private const string ModVersion = "1.1.0";
        private const float SnapshotIntervalSeconds = 5f;

        private class ActionItem
        {
            public string id;
            public string god;
            public string type;
            public string actor_id;
            public string tile_id;
            public string speed_id;
            public string power_id;
            public string description;
            public string resource_id;
            public string trait_id;
            public int count;
            public int x;
            public int y;
        }

        // JsonUtility delivered no actions in game, so the flat action object is read directly.
        // The bridge sends at most one action per response.
        private static string JsonText(string json, string key)
        {
            Match match = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
            return match.Success ? Regex.Unescape(match.Groups[1].Value) : "";
        }

        private static int JsonNumber(string json, string key)
        {
            Match match = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(-?\\d+)");
            int value;
            return match.Success && Int32.TryParse(match.Groups[1].Value, out value) ? value : -1;
        }

        private static ActionItem ParseAction(string json)
        {
            string id = JsonText(json, "id");
            if (id.Length == 0) return null;
            ActionItem item = new ActionItem();
            item.id = id;
            item.god = JsonText(json, "god");
            item.type = JsonText(json, "type");
            item.actor_id = JsonText(json, "actor_id");
            item.tile_id = JsonText(json, "tile_id");
            item.speed_id = JsonText(json, "speed_id");
            item.power_id = JsonText(json, "power_id");
            item.resource_id = JsonText(json, "resource_id");
            item.trait_id = JsonText(json, "trait_id");
            item.count = JsonNumber(json, "count");
            item.x = JsonNumber(json, "x");
            item.y = JsonNumber(json, "y");
            return item;
        }

        private readonly object _stateLock = new object();
        private readonly Queue<string> _incomingActionJson = new Queue<string>();
        private readonly Queue<string> _outgoingResults = new Queue<string>();
        private readonly Queue<ActionItem> _actionQueue = new Queue<ActionItem>();
        private readonly HashSet<string> _queuedActionIds = new HashSet<string>();
        private readonly Dictionary<string, string> _completedActionResults = new Dictionary<string, string>();
        private readonly Queue<string> _completedActionOrder = new Queue<string>();

        private Thread _bridgeThread;
        private volatile bool _running;
        private int _manualRoundRequested;
        private float _nextSnapshotTime;
        private string _worldSnapshotJson = "{\"worldSnapshotAvailable\":false,\"note\":\"Ожидание первого снимка мира.\"}";
        private string _bridgeStatus = "Python-мост не запущен";
        private string _panelText = "Запусти PythonBridge\\start_bridge.bat";
        private string _lastError = "";
        private int _executedActions;
        private const string BatPathKey = "WorldBoxAIBridge.BatPath";
        private string _batPath = "";
        private string _launchMessage = "";
        private float _nextLaunchTime;
        private bool _collapsed;
        private Vector2 _scroll;

        protected override void OnModLoad()
        {
            LogInfo("WorldBox AI Gods Bridge v1.1.0 загружен.");
            LogInfo("Общий мир, телеметрия существ/королевств/городов, ограниченная очередь команд.");
            LogInfo("Команды исполняются только в Update на Unity main thread; список команд ограничен allow-list.");
            _batPath = PlayerPrefs.GetString(BatPathKey, "");
            _running = true;
            _bridgeThread = new Thread(BridgeWorker);
            _bridgeThread.IsBackground = true;
            _bridgeThread.Name = "WorldBoxAIGodsBridge";
            _bridgeThread.Start();
        }

        private void Update()
        {
            if (!_running)
                return;

            if (Time.unscaledTime >= _nextSnapshotTime)
            {
                _nextSnapshotTime = Time.unscaledTime + SnapshotIntervalSeconds;
                RefreshWorldSnapshot();
            }

            ProcessIncomingActionJson();
            ProcessOneAction();
        }

        // ---------- Snapshot / reflection helpers ----------

        private static BindingFlags InstanceFlags
        {
            get { return BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic; }
        }

        private static BindingFlags StaticFlags
        {
            get { return BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic; }
        }

        private static object ReadMember(object target, string name)
        {
            if (target == null) return null;
            Type type = target.GetType();
            try
            {
                FieldInfo field = type.GetField(name, InstanceFlags);
                if (field != null) return field.GetValue(target);
            }
            catch { }
            try
            {
                PropertyInfo property = type.GetProperty(name, InstanceFlags);
                if (property != null && property.GetIndexParameters().Length == 0)
                    return property.GetValue(target, null);
            }
            catch { }
            return null;
        }

        private static object ReadStatic(Type type, string name)
        {
            if (type == null) return null;
            try
            {
                FieldInfo field = type.GetField(name, StaticFlags);
                if (field != null) return field.GetValue(null);
            }
            catch { }
            try
            {
                PropertyInfo property = type.GetProperty(name, StaticFlags);
                if (property != null && property.GetIndexParameters().Length == 0)
                    return property.GetValue(null, null);
            }
            catch { }
            return null;
        }

        private static object InvokeZeroArg(object target, string methodName)
        {
            if (target == null) return null;
            try
            {
                MethodInfo method = target.GetType().GetMethod(methodName, InstanceFlags, null, Type.EmptyTypes, null);
                if (method != null) return method.Invoke(target, null);
            }
            catch { }
            return null;
        }

        private static int ReadInt(object target, string memberName, string methodName)
        {
            // Method first: members such as City.buildings or City.zones are collections,
            // and Convert.ToInt32 on a collection throws, which used to yield 0.
            object value = InvokeZeroArg(target, methodName);
            if (value == null) value = ReadMember(target, memberName);
            if (value == null) return 0;
            ICollection collection = value as ICollection;
            if (collection != null) return collection.Count;
            try { return Convert.ToInt32(value); }
            catch { return 0; }
        }

        private static string ReadText(object target, params string[] memberNames)
        {
            for (int i = 0; i < memberNames.Length; i++)
            {
                object value = ReadMember(target, memberNames[i]);
                if (value == null) value = InvokeZeroArg(target, memberNames[i]);
                if (value != null)
                {
                    string text = value.ToString();
                    if (!String.IsNullOrEmpty(text) && text != value.GetType().FullName)
                        return text;
                }
            }
            return "";
        }

        private static List<object> ReadCollection(object value, int maxItems, out int totalCount)
        {
            List<object> items = new List<object>();
            totalCount = 0;
            IEnumerable enumerable = value as IEnumerable;
            if (enumerable == null) return items;
            try
            {
                foreach (object item in enumerable)
                {
                    totalCount++;
                    if (item != null && items.Count < maxItems)
                        items.Add(item);
                }
            }
            catch { }
            return items;
        }

        private static string EscapeJson(string value)
        {
            if (value == null) return "";
            return value.Replace("\\", "\\\\")
                        .Replace("\"", "\\\"")
                        .Replace("\r", "\\r")
                        .Replace("\n", "\\n")
                        .Replace("\t", "\\t");
        }

        private static string JsonStringArray(List<string> values)
        {
            StringBuilder builder = new StringBuilder();
            builder.Append("[");
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0) builder.Append(",");
                builder.Append("\"").Append(EscapeJson(values[i])).Append("\"");
            }
            builder.Append("]");
            return builder.ToString();
        }

        private static string ReadAssetCatalog(string fieldName, int limit)
        {
            List<string> ids = new List<string>();
            try
            {
                Type managerType = typeof(World).Assembly.GetType("AssetManager");
                object library = ReadStatic(managerType, fieldName);
                object listObject = ReadMember(library, "list");
                int ignored;
                List<object> assets = ReadCollection(listObject, limit, out ignored);
                for (int i = 0; i < assets.Count; i++)
                {
                    string id = ReadText(assets[i], "id");
                    if (!String.IsNullOrEmpty(id) && !id.StartsWith("$") && !id.StartsWith("_"))
                        ids.Add(id);
                }
            }
            catch { }
            return JsonStringArray(ids);
        }

        private void RefreshWorldSnapshot()
        {
            try
            {
                object world = World.world;
                if (world == null)
                    throw new InvalidOperationException("World.world пока недоступен.");

                int unitsTotal = 0;
                int aliveUnits = 0;
                object unitsManager = ReadMember(world, "units");
                int ignoredUnits;
                List<object> unitSample = ReadCollection(unitsManager, 1, out ignoredUnits);
                IEnumerable unitsEnumerable = unitsManager as IEnumerable;
                if (unitsEnumerable != null)
                {
                    foreach (object actor in unitsEnumerable)
                    {
                        unitsTotal++;
                        if (actor != null)
                        {
                            object alive = InvokeZeroArg(actor, "isAlive");
                            if (alive is bool && (bool)alive) aliveUnits++;
                        }
                    }
                }

                object kingdomsManager = ReadMember(world, "kingdoms");
                object citiesManager = ReadMember(world, "cities");
                int kingdomsCount;
                int citiesCount;
                List<object> kingdoms = ReadCollection(kingdomsManager, 20, out kingdomsCount);
                List<object> cities = ReadCollection(citiesManager, 30, out citiesCount);

                StringBuilder kingdomJson = new StringBuilder();
                kingdomJson.Append("[");
                for (int i = 0; i < kingdoms.Count; i++)
                {
                    if (i > 0) kingdomJson.Append(",");
                    object kingdom = kingdoms[i];
                    object ownedCities = ReadMember(kingdom, "cities");
                    int ownedCityCount;
                    ReadCollection(ownedCities, 0, out ownedCityCount);
                    string name = ReadText(kingdom, "name", "id", "getName");
                    if (String.IsNullOrEmpty(name)) name = "Королевство " + (i + 1);
                    int population = ReadInt(kingdom, "population", "getPopulationTotal");
                    int units = ReadInt(kingdom, "unit_count", "countUnits");
                    string species = ReadText(kingdom, "species", "getSpecies");
                    kingdomJson.Append("{\"name\":\"").Append(EscapeJson(name))
                        .Append("\",\"population\":").Append(population)
                        .Append(",\"units\":").Append(units)
                        .Append(",\"cities\":").Append(ownedCityCount)
                        .Append(",\"species\":\"").Append(EscapeJson(species)).Append("\"}");
                }
                kingdomJson.Append("]");

                StringBuilder cityJson = new StringBuilder();
                cityJson.Append("[");
                for (int i = 0; i < cities.Count; i++)
                {
                    if (i > 0) cityJson.Append(",");
                    object city = cities[i];
                    string name = ReadText(city, "name", "id", "getName");
                    if (String.IsNullOrEmpty(name)) name = "Город " + (i + 1);
                    int buildings = ReadInt(city, "buildings", "countBuildings");
                    int warriors = ReadInt(city, "warriors", "countWarriors");
                    int zones = ReadInt(city, "zones", "countZones");
                    int loyalty = ReadInt(city, "loyalty", "getCachedLoyalty");
                    object owner = ReadMember(city, "kingdom");
                    string ownerName = ReadText(owner, "name", "id", "getName");
                    cityJson.Append("{\"name\":\"").Append(EscapeJson(name))
                        .Append("\",\"kingdom\":\"").Append(EscapeJson(ownerName))
                        .Append("\",\"buildings\":").Append(buildings)
                        .Append(",\"warriors\":").Append(warriors)
                        .Append(",\"zones\":").Append(zones)
                        .Append(",\"loyalty\":").Append(loyalty).Append("}");
                }
                cityJson.Append("]");

                Type mapType = world.GetType();
                int width = 0;
                int height = 0;
                try { width = Convert.ToInt32(ReadStatic(mapType, "width")); } catch { }
                try { height = Convert.ToInt32(ReadStatic(mapType, "height")); } catch { }

                string actorIds = ReadAssetCatalog("actor_library", 400);
                string tileIds = ReadAssetCatalog("tiles", 100);
                string powerIds = ReadAssetCatalog("powers", 400);
                string sampledAt = EscapeJson(DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
                string snapshot =
                    "{\"worldSnapshotAvailable\":true," +
                    "\"snapshotVersion\":2," +
                    "\"gameVersion\":\"0.51.2\"," +
                    "\"unitsTotalEntries\":" + unitsTotal + "," +
                    "\"aliveUnits\":" + aliveUnits + "," +
                    "\"kingdomsCount\":" + kingdomsCount + "," +
                    "\"citiesCount\":" + citiesCount + "," +
                    "\"mapWidth\":" + width + "," +
                    "\"mapHeight\":" + height + "," +
                    "\"kingdoms\":" + kingdomJson.ToString() + "," +
                    "\"cities\":" + cityJson.ToString() + "," +
                    "\"actorIds\":" + actorIds + "," +
                    "\"tileIds\":" + tileIds + "," +
                    "\"powerIds\":" + powerIds + "," +
                    "\"resourceIds\":" + ReadAssetCatalog("resources", 200) + "," +
                    "\"traitIds\":" + ReadAssetCatalog("traits", 400) + "," +
                    "\"peoples\":" + PeoplesJson(world) + "," +
                    "\"sampledAtUtc\":\"" + sampledAt + "\"," +
                    "\"note\":\"Telemetry from MapBox manager collections; lists are capped, total counts are complete.\"}";

                lock (_stateLock) { _worldSnapshotJson = snapshot; }
            }
            catch (Exception ex)
            {
                string snapshot = "{\"worldSnapshotAvailable\":false,\"snapshotVersion\":2,\"error\":\"" + EscapeJson(ex.Message) + "\"}";
                lock (_stateLock) { _worldSnapshotJson = snapshot; }
                LogInfo("Не удалось обновить снимок: " + ex.Message);
            }
        }

        // ---------- Action queue: network thread receives; Unity Update executes ----------

        private void ProcessIncomingActionJson()
        {
            while (true)
            {
                string json = null;
                lock (_stateLock)
                {
                    if (_incomingActionJson.Count > 0)
                        json = _incomingActionJson.Dequeue();
                }
                if (String.IsNullOrEmpty(json)) break;
                try
                {
                    ActionItem item = ParseAction(json);
                    if (item == null) continue;
                    lock (_stateLock)
                    {
                        string completedResult;
                        if (_completedActionResults.TryGetValue(item.id, out completedResult))
                        {
                            // The server may redeliver an action if its ACK was lost.
                            // Re-send the cached result instead of executing it twice.
                            if (!_outgoingResults.Contains(completedResult))
                                _outgoingResults.Enqueue(completedResult);
                        }
                        else if (_queuedActionIds.Add(item.id))
                        {
                            _actionQueue.Enqueue(item);
                            LogInfo("Получена команда от " + item.god + ": " + item.type + " [" + item.id + "]");
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogInfo("Не удалось разобрать очередь команд: " + ex.Message);
                }
            }
        }

        private void ProcessOneAction()
        {
            ActionItem item = null;
            lock (_stateLock)
            {
                if (_actionQueue.Count > 0)
                {
                    item = _actionQueue.Dequeue();
                    if (item != null) _queuedActionIds.Remove(item.id);
                }
            }
            if (item == null) return;

            bool ok = false;
            string message = "Команда не выполнена.";
            try
            {
                ok = ExecuteAllowlistedAction(item, out message);
            }
            catch (Exception ex)
            {
                message = ex.GetType().Name + ": " + ex.Message;
                ok = false;
            }

            string resultJson = "{\"id\":\"" + EscapeJson(item.id) + "\",\"god\":\"" + EscapeJson(item.god) +
                "\",\"type\":\"" + EscapeJson(item.type) + "\",\"ok\":" + (ok ? "true" : "false") +
                ",\"message\":\"" + EscapeJson(message) + "\"}";
            lock (_stateLock)
            {
                _outgoingResults.Enqueue(resultJson);
                _completedActionResults[item.id] = resultJson;
                _completedActionOrder.Enqueue(item.id);
                while (_completedActionOrder.Count > 256)
                {
                    string expiredId = _completedActionOrder.Dequeue();
                    _completedActionResults.Remove(expiredId);
                }
                if (ok) _executedActions++;
            }
            LogInfo((ok ? "Команда выполнена: " : "Команда отклонена: ") + item.type + " / " + message);
        }

        private static object GetTileAt(object world, int x, int y)
        {
            if (world == null) return null;
            Type mapType = world.GetType();
            int width = 0;
            int height = 0;
            try { width = Convert.ToInt32(ReadStatic(mapType, "width")); } catch { }
            try { height = Convert.ToInt32(ReadStatic(mapType, "height")); } catch { }
            if (x < 0 || y < 0 || x >= width || y >= height) return null;
            object mapObject = ReadMember(world, "tiles_map");
            Array map = mapObject as Array;
            if (map == null || map.Rank != 2) return null;
            try { return map.GetValue(x, y); }
            catch { return null; }
        }

        private const int PaintRadius = 8;
        private const int SpawnCount = 12;

        private static bool IsLiquid(object tile)
        {
            object tileType = ReadMember(tile, "Type");
            object liquid = ReadMember(tileType, "liquid");
            object ocean = ReadMember(tileType, "ocean");
            return (liquid is bool && (bool)liquid) || (ocean is bool && (bool)ocean);
        }

        // Creatures spawned in water can die at once, so look for the nearest dry tile.
        private static object NearestLand(object world, int x, int y)
        {
            for (int r = 0; r <= 40; r++)
                for (int dx = -r; dx <= r; dx++)
                    for (int dy = -r; dy <= r; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        object found = GetTileAt(world, x + dx, y + dy);
                        if (found != null && !IsLiquid(found)) return found;
                    }
            return GetTileAt(world, x, y);
        }

        private static bool CallWithDefaults(object target, string name, object[] first)
        {
            if (target == null) return false;
            foreach (MethodInfo method in target.GetType().GetMethods(InstanceFlags))
            {
                ParameterInfo[] p = method.GetParameters();
                if (method.Name != name || p.Length < first.Length) continue;
                object[] args = new object[p.Length];
                bool fits = true;
                for (int i = 0; i < p.Length && fits; i++)
                {
                    if (i < first.Length) { args[i] = first[i]; fits = p[i].ParameterType.IsInstanceOfType(first[i]); }
                    else { fits = p[i].IsOptional; args[i] = p[i].DefaultValue; }
                }
                if (!fits) continue;
                method.Invoke(target, args);
                return true;
            }
            return false;
        }

        private static IEnumerable<object> LivingUnits(object world)
        {
            IEnumerable units = ReadMember(world, "units") as IEnumerable;
            if (units == null) yield break;
            foreach (object actor in units)
            {
                object alive = actor == null ? null : InvokeZeroArg(actor, "isAlive");
                if (alive is bool && (bool)alive) yield return actor;
            }
        }

        private static bool GiveToPeople(object world, ActionItem item, out string message)
        {
            bool trait = item.type == "give_trait";
            HashSet<object> cities = new HashSet<object>();
            int given = 0;
            foreach (object actor in new List<object>(LivingUnits(world)))
            {
                if (ReadText(ReadMember(actor, "asset"), "id") != item.actor_id) continue;
                if (trait)
                {
                    if (CallWithDefaults(actor, "addTrait", new object[] { item.trait_id })) given++;
                }
                else
                {
                    object city = ReadMember(actor, "city");
                    if (city != null) cities.Add(city);
                }
            }
            if (trait)
            {
                message = "Черту " + item.trait_id + " получили " + item.actor_id + ": " + given + ".";
                return given > 0;
            }
            foreach (object city in cities)
            {
                if (CallWithDefaults(city, "addResourcesToRandomStockpile", new object[] { item.resource_id, item.count }) ||
                    CallWithDefaults(city, "addResources", new object[] { item.resource_id, item.count }))
                    given++;
            }
            message = cities.Count == 0 ? "У народа " + item.actor_id + " пока нет городов."
                : given == 0 ? "Метод выдачи ресурсов в этой сборке не найден."
                : item.resource_id + " x" + item.count + " получили города: " + given + ".";
            return given > 0;
        }

        // Count and centre of each people, so the gods know where to help and where to strike.
        private static string PeoplesJson(object world)
        {
            StringBuilder json = new StringBuilder("{");
            foreach (string race in new string[] { "human", "orc" })
            {
                int count = 0;
                long sumX = 0, sumY = 0;
                HashSet<object> cities = new HashSet<object>();
                foreach (object actor in LivingUnits(world))
                {
                    if (ReadText(ReadMember(actor, "asset"), "id") != race) continue;
                    object tile = ReadMember(actor, "current_tile");
                    if (tile == null) continue;
                    count++;
                    sumX += ReadInt(tile, "x", "getX");
                    sumY += ReadInt(tile, "y", "getY");
                    object city = ReadMember(actor, "city");
                    if (city != null) cities.Add(city);
                }
                if (json.Length > 1) json.Append(",");
                json.Append("\"").Append(race).Append("\":{\"count\":").Append(count)
                    .Append(",\"cities\":").Append(cities.Count)
                    .Append(",\"x\":").Append(count == 0 ? 0 : sumX / count)
                    .Append(",\"y\":").Append(count == 0 ? 0 : sumY / count).Append("}");
            }
            return json.Append("}").ToString();
        }

        private static object ResolveAsset(string libraryField, string id)
        {
            if (String.IsNullOrEmpty(id)) return null;
            Type managerType = typeof(World).Assembly.GetType("AssetManager");
            object library = ReadStatic(managerType, libraryField);
            if (library == null) return null;
            try
            {
                MethodInfo get = library.GetType().GetMethod("get", InstanceFlags, null, new Type[] { typeof(string) }, null);
                if (get != null) return get.Invoke(library, new object[] { id });
            }
            catch { }
            return null;
        }

        private static bool ExecuteAllowlistedAction(ActionItem item, out string message)
        {
            message = "";
            object world = World.world;
            if (world == null)
            {
                message = "Мир не загружен.";
                return false;
            }

            if (item.type == "set_speed")
            {
                string[] allowed = new string[] { "slow_mo", "x1", "x2", "x3", "x5", "x10", "x15", "x20" };
                bool valid = false;
                for (int i = 0; i < allowed.Length; i++) if (allowed[i] == item.speed_id) valid = true;
                if (!valid) { message = "Неизвестный идентификатор скорости."; return false; }
                Type configType = typeof(World).Assembly.GetType("Config");
                MethodInfo speedMethod = configType == null ? null : configType.GetMethod("setWorldSpeed", StaticFlags, null, new Type[] { typeof(string), typeof(bool) }, null);
                if (speedMethod == null) { message = "Config.setWorldSpeed(string,bool) не найден."; return false; }
                speedMethod.Invoke(null, new object[] { item.speed_id, true });
                message = "Скорость мира изменена на " + item.speed_id + ".";
                return true;
            }

            if (item.type == "give_resource" || item.type == "give_trait")
                return GiveToPeople(world, item, out message);

            object tile = GetTileAt(world, item.x, item.y);
            if (tile == null)
            {
                message = "Клетка карты не найдена или координаты вне карты.";
                return false;
            }

            if (item.type == "invoke_power")
            {
                object power = ResolveAsset("powers", item.power_id);
                if (power == null) { message = "power_id отсутствует в AssetManager.powers."; return false; }
                // Brush powers first: they cover an area and many powers have nothing else.
                string[] fields = { "click_power_brush_action", "click_brush_action", "click_action", "click_power_action" };
                Delegate powerAction = null;
                bool brush = false;
                for (int i = 0; i < fields.Length && powerAction == null; i++)
                {
                    powerAction = ReadMember(power, fields[i]) as Delegate;
                    brush = i < 2;
                }
                if (powerAction == null) { message = "У силы " + item.power_id + " нет обработчика клика (только для интерфейса)."; return false; }
                ParameterInfo[] p2 = powerAction.Method.GetParameters();
                object second = p2.Length == 2 && p2[1].ParameterType == typeof(string) ? (object)item.power_id : power;
                Type config = typeof(World).Assembly.GetType("Config");
                FieldInfo brushField = config == null ? null : config.GetField("current_brush", StaticFlags);
                PropertyInfo brushProperty = config == null ? null : config.GetProperty("current_brush", StaticFlags);
                object previous = ReadStatic(config, "current_brush");
                Action<object> setBrush = value =>
                {
                    if (brushField != null) brushField.SetValue(null, value);
                    else if (brushProperty != null && brushProperty.CanWrite) brushProperty.SetValue(null, value, null);
                };
                try
                {
                    if (brush) setBrush("circ_5");
                    object result = powerAction.DynamicInvoke(new object[] { tile, second });
                    if (result is bool && !(bool)result) { message = "Игра не приняла силу " + item.power_id + "."; return false; }
                }
                finally
                {
                    if (brush && previous != null) setBrush(previous);
                }
                message = "Сила " + item.power_id + " применена в (" + item.x + "," + item.y + ").";
                return true;
            }

            if (item.type == "paint_tile")
            {
                object tileAsset = ResolveAsset("tiles", item.tile_id);
                if (tileAsset == null) { message = "tile_id отсутствует в AssetManager.tiles."; return false; }
                MethodInfo setTile = tile.GetType().GetMethod("setTileType", InstanceFlags, null, new Type[] { typeof(string) }, null);
                if (setTile == null) { message = "WorldTile.setTileType(string) не найден."; return false; }
                int painted = 0;
                for (int dx = -PaintRadius; dx <= PaintRadius; dx++)
                    for (int dy = -PaintRadius; dy <= PaintRadius; dy++)
                    {
                        if (dx * dx + dy * dy > PaintRadius * PaintRadius) continue;
                        object target = GetTileAt(world, item.x + dx, item.y + dy);
                        if (target == null) continue;
                        setTile.Invoke(target, new object[] { item.tile_id });
                        painted++;
                    }
                message = "Изменено клеток: " + painted + " вокруг (" + item.x + "," + item.y + ") на " + item.tile_id + ".";
                return true;
            }

            if (item.type == "spawn_actor")
            {
                object actorAsset = ResolveAsset("actor_library", item.actor_id);
                if (actorAsset == null) { message = "actor_id отсутствует в AssetManager.actor_library."; return false; }
                object unitsManager = ReadMember(world, "units");
                if (unitsManager == null) { message = "ActorManager не найден."; return false; }
                MethodInfo spawn = null;
                MethodInfo[] methods = unitsManager.GetType().GetMethods(InstanceFlags);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name != "spawnNewUnit") continue;
                    ParameterInfo[] p = methods[i].GetParameters();
                    if (p.Length == 8 && p[0].ParameterType == typeof(string) && p[1].ParameterType.IsInstanceOfType(tile) &&
                        p[2].ParameterType == typeof(bool) && p[3].ParameterType == typeof(bool) && p[4].ParameterType == typeof(float) &&
                        p[6].ParameterType == typeof(bool) && p[7].ParameterType == typeof(bool))
                    {
                        spawn = methods[i];
                        break;
                    }
                }
                if (spawn == null) { message = "Подтверждённая сигнатура spawnNewUnit не найдена."; return false; }
                object land = NearestLand(world, item.x, item.y);
                int created = 0;
                int wanted = item.count > 0 ? Math.Min(item.count, SpawnCount) : SpawnCount;
                for (int i = 0; i < wanted; i++)
                {
                    // Only adults found villages and kingdoms, so ask the game for grown units.
                    object[] args = new object[] { item.actor_id, land, false, false, 6f, null, false, true };
                    if (spawn.Invoke(unitsManager, args) != null) created++;
                }
                if (created == 0) { message = "spawnNewUnit вернул null."; return false; }
                message = "Создано существ " + item.actor_id + ": " + created + " около (" + item.x + "," + item.y + ").";
                return true;
            }

            message = "Тип команды не входит в allow-list.";
            return false;
        }

        // ---------- Network bridge thread ----------

        private void BridgeWorker()
        {
            while (_running)
            {
                try
                {
                    string snapshot;
                    lock (_stateLock) { snapshot = _worldSnapshotJson; }
                    using (WebClient client = new WebClient())
                    {
                        client.Encoding = Encoding.UTF8;
                        client.Headers[HttpRequestHeader.ContentType] = "application/json";
                        string heartbeat = "{\"mod\":\"WorldBox AI Gods Bridge\",\"modVersion\":\"" + ModVersion +
                            "\",\"gameVersion\":\"0.51.2\",\"status\":\"loaded\",\"worldSnapshot\":" + snapshot + "}";
                        client.UploadString(BridgeBaseUrl + "/api/mod/heartbeat", "POST", heartbeat);

                        if (Interlocked.Exchange(ref _manualRoundRequested, 0) == 1)
                            client.UploadString(BridgeBaseUrl + "/api/round", "POST", "{}");

                        string actionJson = client.DownloadString(BridgeBaseUrl + "/api/mod/next-actions");
                        if (!String.IsNullOrEmpty(actionJson))
                        {
                            lock (_stateLock) { _incomingActionJson.Enqueue(actionJson); }
                        }

                        string resultJson = null;
                        lock (_stateLock)
                        {
                            if (_outgoingResults.Count > 0) resultJson = _outgoingResults.Peek();
                        }
                        if (!String.IsNullOrEmpty(resultJson))
                        {
                            // Only remove an ACK after the bridge confirms the POST.
                            client.UploadString(BridgeBaseUrl + "/api/mod/action-result", "POST", resultJson);
                            lock (_stateLock)
                            {
                                if (_outgoingResults.Count > 0 && _outgoingResults.Peek() == resultJson)
                                    _outgoingResults.Dequeue();
                            }
                        }

                        string panel = client.DownloadString(BridgeBaseUrl + "/api/mod/panel");
                        lock (_stateLock)
                        {
                            _bridgeStatus = "Подключено к Python";
                            _panelText = panel ?? "";
                            _lastError = "";
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (_stateLock)
                    {
                        _bridgeStatus = "Нет соединения с Python";
                        _lastError = ex.Message;
                        _panelText = "Запусти PythonBridge\\start_bridge.bat\nАдрес: " + BridgeBaseUrl;
                    }
                }
                Thread.Sleep(1500);
            }
        }

        private void OnGUI()
        {
            string status;
            string panel;
            string error;
            int executed;
            int queued;
            lock (_stateLock)
            {
                status = _bridgeStatus;
                panel = _panelText;
                error = _lastError;
                executed = _executedActions;
                queued = _actionQueue.Count;
            }
            float height = _collapsed ? 40f : Mathf.Max(360f, Mathf.Min(720f, Screen.height - 220f));
            GUI.Box(new Rect(12, 12, 580, height), "WorldBox AI Gods Bridge v" + ModVersion);
            if (GUI.Button(new Rect(504, 16, 82, 22), _collapsed ? "Открыть" : "Свернуть"))
                _collapsed = !_collapsed;
            if (_collapsed) return;

            GUI.Label(new Rect(24, 42, 555, 22), "Мост: " + status);
            string text = String.IsNullOrEmpty(error) ? panel : panel + "\n\nОшибка связи: " + error;
            float textHeight = GUI.skin.label.CalcHeight(new GUIContent(text), 530f);
            float viewHeight = height - 200f;
            _scroll = GUI.BeginScrollView(new Rect(24, 68, 558, viewHeight), _scroll, new Rect(0, 0, 532, textHeight));
            GUI.Label(new Rect(0, 0, 530, textHeight), text);
            GUI.EndScrollView();

            float y = 68f + viewHeight + 6f;
            GUI.Label(new Rect(24, y, 555, 22), "Команд выполнено: " + executed + " | локальная очередь: " + queued);
            GUI.Label(new Rect(24, y + 22, 555, 22), "Путь к start_bridge.bat (вставь Ctrl+V):");
            string typed = GUI.TextField(new Rect(24, y + 44, 555, 24), _batPath);
            if (typed != _batPath)
            {
                _batPath = typed;
                PlayerPrefs.SetString(BatPathKey, typed);
            }
            if (GUI.Button(new Rect(24, y + 74, 180, 30), "Запустить мост"))
                LaunchBridge(status);
            if (GUI.Button(new Rect(214, y + 74, 180, 30), "Следующий раунд ИИ"))
                Interlocked.Exchange(ref _manualRoundRequested, 1);
            GUI.Label(new Rect(24, y + 106, 555, 22), _launchMessage);
        }

        private void LaunchBridge(string status)
        {
            if (status == "Подключено к Python") { _launchMessage = "Мост уже запущен."; return; }
            if (Time.unscaledTime < _nextLaunchTime) return;
            string path = _batPath.Trim().Trim('"');
            try
            {
                if (Directory.Exists(path)) path = Path.Combine(path, "start_bridge.bat");
                if (!File.Exists(path) || Path.GetFileName(path).ToLowerInvariant() != "start_bridge.bat")
                {
                    _launchMessage = "Файл start_bridge.bat по этому пути не найден.";
                    return;
                }
                ProcessStartInfo info = new ProcessStartInfo(path);
                info.WorkingDirectory = Path.GetDirectoryName(path);
                info.UseShellExecute = true;
                Process.Start(info);
                _nextLaunchTime = Time.unscaledTime + 8f;
                _launchMessage = "Мост запускается...";
            }
            catch (Exception ex)
            {
                _launchMessage = "Не удалось запустить: " + ex.Message;
                LogInfo(_launchMessage);
            }
        }

        private void OnDestroy() { StopBridge(); }
        private void OnApplicationQuit() { StopBridge(); }

        private void StopBridge()
        {
            _running = false;
            if (_bridgeThread != null && _bridgeThread.IsAlive)
                _bridgeThread.Join(250);
        }
    }
}
