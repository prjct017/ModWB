using NeoModLoader.api;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;

namespace WorldBoxAIBridge
{
    /// <summary>
    /// WorldBox AI Gods Bridge v1.0.2.
    /// Reads live world data on Unity's main thread and executes a small allow-list
    /// of AI commands on the same thread. Network work stays on a background thread.
    /// </summary>
    public class ModClass : BasicMod<ModClass>
    {
        private const string BridgeBaseUrl = "http://127.0.0.1:8765";
        private const string ModVersion = "1.0.2";
        private const float SnapshotIntervalSeconds = 5f;

        [Serializable]
        private class ActionEnvelope
        {
            public ActionItem[] actions;
        }

        [Serializable]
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
            public int x;
            public int y;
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

        protected override void OnModLoad()
        {
            LogInfo("WorldBox AI Gods Bridge v1.0.2 загружен.");
            LogInfo("Общий мир, телеметрия существ/королевств/городов, ограниченная очередь команд.");
            LogInfo("Команды исполняются только в Update на Unity main thread; список команд ограничен allow-list.");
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
            object value = ReadMember(target, memberName);
            if (value == null) value = InvokeZeroArg(target, methodName);
            try { return value == null ? 0 : Convert.ToInt32(value); }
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

                string actorIds = ReadAssetCatalog("actor_library", 100);
                string tileIds = ReadAssetCatalog("tiles", 100);
                string powerIds = ReadAssetCatalog("powers", 100);
                string sampledAt = EscapeJson(DateTime.UtcNow.ToString("o"));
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
                    ActionEnvelope envelope = JsonUtility.FromJson<ActionEnvelope>(json);
                    if (envelope != null && envelope.actions != null)
                    {
                        lock (_stateLock)
                        {
                            for (int i = 0; i < envelope.actions.Length; i++)
                            {
                                ActionItem item = envelope.actions[i];
                                if (item == null || String.IsNullOrEmpty(item.id)) continue;

                                string completedResult;
                                if (_completedActionResults.TryGetValue(item.id, out completedResult))
                                {
                                    // The server may redeliver an action if its ACK was lost.
                                    // Re-send the cached result instead of executing it twice.
                                    if (!_outgoingResults.Contains(completedResult))
                                        _outgoingResults.Enqueue(completedResult);
                                    continue;
                                }

                                if (_queuedActionIds.Add(item.id))
                                {
                                    _actionQueue.Enqueue(item);
                                    LogInfo("Получена команда от " + item.god + ": " + item.type + " [" + item.id + "]");
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (_stateLock) { _lastError = "Не удалось разобрать очередь команд: " + ex.Message; }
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
                object actionObject = ReadMember(power, "click_action");
                if (!(actionObject is Delegate)) actionObject = ReadMember(power, "click_power_action");
                Delegate powerAction = actionObject as Delegate;
                if (powerAction == null) { message = "Для этого GodPower не найдена проверенная click_action/click_power_action."; return false; }
                ParameterInfo[] powerParams = powerAction.Method.GetParameters();
                if (powerParams.Length != 2 || !powerParams[0].ParameterType.IsInstanceOfType(tile))
                {
                    message = "Сигнатура GodPower click action не совпала с (WorldTile, id/GodPower).";
                    return false;
                }
                object secondArg = powerParams[1].ParameterType == typeof(string) ? (object)item.power_id : power;
                if (secondArg == null || !powerParams[1].ParameterType.IsInstanceOfType(secondArg))
                {
                    message = "Не удалось безопасно сопоставить аргумент GodPower.";
                    return false;
                }
                object powerResult = powerAction.DynamicInvoke(new object[] { tile, secondArg });
                if (powerResult is bool && !(bool)powerResult)
                {
                    message = "Игровой обработчик GodPower отклонил действие.";
                    return false;
                }
                message = "GodPower " + item.power_id + " отправлена клетке (" + item.x + "," + item.y + ").";
                return true;
            }

            if (item.type == "paint_tile")
            {
                object tileAsset = ResolveAsset("tiles", item.tile_id);
                if (tileAsset == null) { message = "tile_id отсутствует в AssetManager.tiles."; return false; }
                MethodInfo setTile = tile.GetType().GetMethod("setTileType", InstanceFlags, null, new Type[] { typeof(string) }, null);
                if (setTile == null) { message = "WorldTile.setTileType(string) не найден."; return false; }
                setTile.Invoke(tile, new object[] { item.tile_id });
                message = "Клетка (" + item.x + "," + item.y + ") изменена на " + item.tile_id + ".";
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
                object[] args = new object[] { item.actor_id, tile, false, false, 6f, null, false, false };
                object spawned = spawn.Invoke(unitsManager, args);
                if (spawned == null) { message = "spawnNewUnit вернул null."; return false; }
                message = "Создано существо " + item.actor_id + " в клетке (" + item.x + "," + item.y + ").";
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
            GUI.Box(new Rect(12, 12, 450, 320), "WorldBox AI Gods Bridge v" + ModVersion);
            GUI.Label(new Rect(24, 42, 425, 24), "Мост: " + status);
            GUI.Label(new Rect(24, 68, 425, 195), panel);
            GUI.Label(new Rect(24, 264, 425, 20), "Команд выполнено: " + executed + " | локальная очередь: " + queued);
            if (!String.IsNullOrEmpty(error))
                GUI.Label(new Rect(24, 286, 425, 18), "Ошибка связи: " + error);
            if (GUI.Button(new Rect(24, 306, 190, 28), "Следующий раунд ИИ"))
                Interlocked.Exchange(ref _manualRoundRequested, 1);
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
