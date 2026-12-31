using System.Linq.Expressions;
using System.Reflection;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Ui;
using Meitou.Modding;

namespace BlacksmithOrdersMeitou;

/// <summary>
/// Bridges to MeitouClient's built-in item icon renderer.
/// - Weapons: uses TryDrawItemIcon (full weapon visible, original framing).
/// - Armour / non-weapon items: renders using the item's true Kenshi inventory footprint (width:height)
///   so power-of-two textures (e.g. 256x512) are never horizontally squished.
/// </summary>
public sealed class ItemIconBridge
{
    delegate bool TryDrawIconDelegate(object canvas, object player, string record, string material, string colour, UiRect box, float radius);
    delegate bool TryDrawAspectDelegate(object canvas, object player, string record, string material, string colour, UiRect box, int aspectW, int aspectH, float radius);

    readonly ModInterface _modInterface;
    readonly string _modId;
    readonly GameDatabase _db;
    readonly Dictionary<string, (int W, int H)> _footprintCache = new(StringComparer.Ordinal);

    bool _resolved;
    bool _available;
    TryDrawIconDelegate? _tryDraw;
    TryDrawAspectDelegate? _tryDrawAspect;
    FieldInfo? _canvasField;
    FieldInfo? _hubField;
    MethodInfo? _hostIfAnyMethod;
    FieldInfo? _playerField;

    public ItemIconBridge(ModInterface modInterface, string modId, GameDatabase db)
    {
        _modInterface = modInterface;
        _modId = modId;
        _db = db;
    }

    public bool TryDraw(IMeitouCanvas ui, string itemRecord, UiRect box, string material = "", float radius = 2f, bool isWeapon = false)
    {
        if (string.IsNullOrEmpty(itemRecord)) return false;

        EnsureInitialized(ui);
        if (!_available || _canvasField is null) return false;

        try
        {
            object? kitCanvas = _canvasField.GetValue(ui);
            object? hub = _hubField?.GetValue(_modInterface);
            object? host = hub is not null ? _hostIfAnyMethod?.Invoke(hub, [_modId]) : null;
            object? player = host is not null ? _playerField?.GetValue(host) : null;
            if (kitCanvas is null || player is null) return false;

            if (!isWeapon && _tryDrawAspect is not null)
            {
                var (w, h) = GetFootprint(itemRecord);
                if (w > 0 && h > 0)
                    return _tryDrawAspect(kitCanvas, player, itemRecord, material, "", box, w, h, radius);
            }

            return _tryDraw is not null && _tryDraw(kitCanvas, player, itemRecord, material, "", box, radius);
        }
        catch
        {
            _available = false;
            return false;
        }
    }

    (int W, int H) GetFootprint(string recordId)
    {
        if (_footprintCache.TryGetValue(recordId, out var cached)) return cached;

        (int W, int H) fp = (0, 0);
        if (_db.Find(recordId) is { } rec && rec.Type == FcsRecordType.Armour)
        {
            int w = Math.Max(1, rec.GetInt("inventory footprint width", 1));
            int h = Math.Max(1, rec.GetInt("inventory footprint height", 1));
            fp = (w, h);
        }

        _footprintCache[recordId] = fp;
        return fp;
    }

    public static UiRect FitAspectRect(UiRect box, int aspectW, int aspectH)
    {
        if (aspectW <= 0 || aspectH <= 0 || box.Width <= 0f || box.Height <= 0f) return box;

        float scale = MathF.Min(box.Width / aspectW, box.Height / aspectH);
        float w = aspectW * scale;
        float h = aspectH * scale;
        return new UiRect(box.X + (box.Width - w) * 0.5f, box.Y + (box.Height - h) * 0.5f, w, h);
    }

    void EnsureInitialized(IMeitouCanvas ui)
    {
        if (_resolved) return;
        _resolved = true;

        try
        {
            const BindingFlags anyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags anyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            var clientAsm = typeof(ModInterface).Assembly;
            var helpersType = clientAsm.GetType("Meitou.Game.Ui.Hud.MeitouPanelHelpers");
            var kitCanvasType = clientAsm.GetType("Meitou.Game.Ui.Kit.KitCanvas");
            var playerType = clientAsm.GetType("Meitou.Game.PlayerInterface");
            var playerModIfType = clientAsm.GetType("Meitou.Game.Ui.PlayerModInterface");
            var hubType = typeof(ModInterface).Assembly.GetType("Meitou.Modding.ModInterfaceHub");

            if (helpersType is null || kitCanvasType is null || playerType is null || playerModIfType is null || hubType is null)
                return;

            var drawMethod = helpersType.GetMethod(
                "TryDrawItemIcon",
                anyStatic,
                binder: null,
                types: [kitCanvasType, playerType, typeof(string), typeof(string), typeof(string), typeof(UiRect), typeof(float)],
                modifiers: null);

            _canvasField = ui.GetType().GetFields(anyInstance).FirstOrDefault(f => f.FieldType == kitCanvasType);
            _hubField = typeof(ModInterface).GetFields(anyInstance).FirstOrDefault(f => f.FieldType == hubType);
            _hostIfAnyMethod = hubType.GetMethod("HostIfAny", anyInstance);
            _playerField = playerModIfType.GetFields(anyInstance).FirstOrDefault(f => f.FieldType == playerType);

            if (_canvasField is null || _hubField is null || _hostIfAnyMethod is null || _playerField is null)
                return;

            var pCanvas = Expression.Parameter(typeof(object), "canvas");
            var pPlayer = Expression.Parameter(typeof(object), "player");
            var pRecord = Expression.Parameter(typeof(string), "record");
            var pMat = Expression.Parameter(typeof(string), "material");
            var pCol = Expression.Parameter(typeof(string), "colour");
            var pBox = Expression.Parameter(typeof(UiRect), "box");
            var pRadius = Expression.Parameter(typeof(float), "radius");

            if (drawMethod is not null)
            {
                var call = Expression.Call(
                    drawMethod,
                    Expression.Convert(pCanvas, kitCanvasType),
                    Expression.Convert(pPlayer, playerType),
                    pRecord, pMat, pCol, pBox, pRadius);
                _tryDraw = Expression.Lambda<TryDrawIconDelegate>(call, pCanvas, pPlayer, pRecord, pMat, pCol, pBox, pRadius).Compile();
            }

            // Build aspect-corrected renderer via MeitouPanelHelpers.ItemIconTexture + KitCanvas.Renderer.Texture(...)
            var iconTexMethod = helpersType.GetMethod(
                "ItemIconTexture",
                anyStatic,
                binder: null,
                types: [playerType, typeof(string), typeof(string), typeof(string)],
                modifiers: null);
            var rendererProp = kitCanvasType.GetProperty("Renderer", anyInstance);
            var textureMethod = rendererProp?.PropertyType.GetMethods(anyInstance)
                .FirstOrDefault(m => m.Name == "Texture" && m.GetParameters().Length >= 6);

            if (iconTexMethod is not null && rendererProp is not null && textureMethod is not null)
            {
                var pAspW = Expression.Parameter(typeof(int), "aspectW");
                var pAspH = Expression.Parameter(typeof(int), "aspectH");
                var fitMethod = typeof(ItemIconBridge).GetMethod(nameof(FitAspectRect), BindingFlags.Public | BindingFlags.Static)!;

                var nullableType = iconTexMethod.ReturnType;
                var texVar = Expression.Variable(nullableType, "texOpt");
                var valVar = Expression.Variable(nullableType.GetGenericArguments()[0], "texVal");
                var retLabel = Expression.Label(typeof(bool));

                var getTexCall = Expression.Call(iconTexMethod, Expression.Convert(pPlayer, playerType), pRecord, pMat, pCol);
                var hasValue = Expression.Property(texVar, "HasValue");
                var valueExpr = Expression.Property(texVar, "Value");
                var fitExpr = Expression.Call(fitMethod, pBox, pAspW, pAspH);
                var rendererExpr = Expression.Property(Expression.Convert(pCanvas, kitCanvasType), rendererProp);

                var texParams = textureMethod.GetParameters();
                var argList = new List<Expression>(texParams.Length)
                {
                    Expression.Field(valVar, "Item1"), // SampledTexture
                    fitExpr,                           // UiRect
                    Expression.Constant(new System.Numerics.Vector4(0f, 0f, 1f, 1f)), // uvBounds
                    Expression.Constant(System.Numerics.Vector4.One),                 // tint
                    pRadius,                           // radius
                    Expression.Field(valVar, "Item4"), // flipV
                };
                for (int i = 6; i < texParams.Length; i++)
                    argList.Add(Expression.Default(texParams[i].ParameterType));

                var drawBlock = Expression.Block(
                    [texVar, valVar],
                    Expression.Assign(texVar, getTexCall),
                    Expression.IfThen(
                        Expression.Not(hasValue),
                        Expression.Return(retLabel, Expression.Constant(false))),
                    Expression.Assign(valVar, valueExpr),
                    Expression.Call(rendererExpr, textureMethod, argList),
                    Expression.Return(retLabel, Expression.Constant(true)),
                    Expression.Label(retLabel, Expression.Constant(false)));

                _tryDrawAspect = Expression.Lambda<TryDrawAspectDelegate>(
                    drawBlock, pCanvas, pPlayer, pRecord, pMat, pCol, pBox, pAspW, pAspH, pRadius).Compile();
            }

            _available = _tryDraw is not null || _tryDrawAspect is not null;
        }
        catch
        {
            _available = false;
        }
    }
}
