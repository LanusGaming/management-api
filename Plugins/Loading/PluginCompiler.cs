using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Management.Api.Plugins.Language;
using YamlDotNet.RepresentationModel;

namespace Management.Api.Plugins.Loading;

// Reads one plugin file (plus its .env) and checks everything the spec's section 7.1 lists. Collects
// as many errors as it can in one go; a plugin with any error isn't returned.
public static partial class PluginCompiler
{
    [GeneratedRegex("^[a-z][a-z0-9_]*$")]
    private static partial Regex NamePattern();

    public static PluginLoadResult Compile(string id, string file, string yaml, string? envFile, string? envText,
        IReadOnlyDictionary<Severity, NotificationSettings> defaults, bool builtIn = false)
    {
        var errors = new List<PluginError>();
        var variables = envText is null
            ? new Dictionary<string, string>()
            : EnvFile.Parse(envText, envFile ?? ".env", errors);

        var source = new YamlSource(file, yaml);
        var plugin = new Compilation(id, source, variables, defaults, builtIn).Run();
        errors.AddRange(source.Errors);
        return new PluginLoadResult(id, errors.Count == 0 ? plugin : null, errors);
    }

    // An event as written, before its names are resolved
    private sealed class EventSyntax
    {
        public required string Name { get; init; }
        public required YamlNode KeyNode { get; init; }
        public required string Hash { get; init; }
        public Severity? Severity { get; set; }
        public IReadOnlyList<TriggerRef> TriggerRefs { get; set; } = [];
        public Expr? Condition { get; set; }
        public DataSpec? Data { get; set; }
        public MessageText? Message { get; set; }
        public EndClause? End { get; set; }

        // Parse errors: names can't be resolved, so later checks are skipped
        public bool Broken { get; set; }

        public List<Trigger> Triggers { get; } = [];
        public List<Trigger> EndTriggers { get; } = [];
        public TimeSpan DataDelay { get; set; }
    }

    private sealed class Scope(Compilation compilation, bool windows) : ICheckScope
    {
        public Dictionary<string, StaticType> Names { get; } = new(StringComparer.Ordinal);
        public Func<string, string?>? Explainer { get; init; }

        public StaticType? Identifier(string name) => Names.GetValueOrDefault(name);
        public StaticType? Event(string name) => compilation.EventTypeForWindow(name);
        public bool WindowsAllowed => windows;
        public IEnumerable<string> KnownNames => Names.Keys.Concat(compilation.EventNames);
        public string? Explain(string name) => Explainer?.Invoke(name);
    }

    private sealed class Compilation(
        string id,
        YamlSource source,
        IReadOnlyDictionary<string, string> variables,
        IReadOnlyDictionary<Severity, NotificationSettings> defaults,
        bool builtIn)
    {
        private readonly Dictionary<string, SourceDefinition> _sources = new(StringComparer.Ordinal);
        private readonly List<EventSyntax> _events = [];
        private readonly Dictionary<string, EventSyntax> _eventsByName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, StaticType> _types = new(StringComparer.Ordinal);
        private readonly HashSet<string> _resolving = new(StringComparer.Ordinal);
        private readonly List<WindowUse> _windows = [];

        public IEnumerable<string> EventNames => _eventsByName.Keys;

        public PluginDefinition? Run()
        {
            if (source.LoadRoot() is not { } root)
                return null;

            CheckVariablePlacement(root);

            string? description = null;
            YamlNode? sourcesNode = null, eventsNode = null, notificationsNode = null;
            foreach (var (keyNode, valueNode) in root.Children)
            {
                switch (YamlSource.Key(keyNode))
                {
                    case "description":
                        description = source.Scalar(valueNode, "description")?.Value;
                        break;
                    case "sources":
                        sourcesNode = valueNode;
                        break;
                    case "events":
                        eventsNode = valueNode;
                        break;
                    case "notifications":
                        notificationsNode = valueNode;
                        break;
                    default:
                        source.Error(keyNode, $"unknown key '{YamlSource.Key(keyNode)}' (a plugin has description, sources, events and notifications)");
                        break;
                }
            }

            if (sourcesNode is null)
                source.Error(TextPosition.Start, "'sources' is missing");
            else
                ReadSources(sourcesNode);

            if (eventsNode is null)
            {
                source.Error(TextPosition.Start, "'events' is missing");
                return null;
            }

            ReadEvents(eventsNode);
            foreach (var syntax in _events.Where(e => !e.Broken))
                ResolveTriggers(syntax);
            CheckCycles();
            foreach (var syntax in _events.Where(e => !e.Broken))
                ResolveType(syntax.Name);

            var definitions = new List<(EventSyntax Syntax, EventDefinition Partial)>();
            foreach (var syntax in _events.Where(e => !e.Broken))
                definitions.Add((syntax, CheckEvent(syntax)));

            var overrides = notificationsNode is null ? null : ReadNotifications(notificationsNode);

            if (source.Errors.Count > 0)
                return null;

            var longest = _windows
                .GroupBy(w => w.Event)
                .ToDictionary(g => g.Key, g => g.Max(w => w.Duration.Duration()));

            return new PluginDefinition
            {
                Id = id,
                Description = description,
                Sources = _sources,
                Events = definitions.Select(d => new EventDefinition
                {
                    Name = d.Partial.Name,
                    Severity = d.Partial.Severity,
                    Triggers = d.Partial.Triggers,
                    Condition = d.Partial.Condition,
                    Delay = d.Partial.Delay,
                    Data = d.Partial.Data,
                    Message = d.Partial.Message,
                    End = d.Partial.End,
                    Type = d.Partial.Type,
                    Hash = d.Partial.Hash,
                    LongestWindow = longest.GetValueOrDefault(d.Syntax.Name),
                    Notifications = ResolveNotifications(d.Syntax, overrides),
                }).ToList(),
            };
        }

        // --- names ---

        private bool CheckName(YamlNode node, string name, string what)
        {
            if (!NamePattern().IsMatch(name))
            {
                source.Error(node, $"'{name}' isn't a valid {what} name (lowercase letters, digits and _, starting with a letter)");
                return false;
            }
            if (Parser.IsKeyword(name))
            {
                source.Error(node, $"'{name}' is a reserved word and can't be a {what} name");
                return false;
            }
            // Function names are fine: calls need parentheses, and names in scope come first
            return true;
        }

        // ${…} is only allowed in sources, not in their type (spec 2)
        private void CheckVariablePlacement(YamlMappingNode root)
        {
            foreach (var (keyNode, valueNode) in root.Children)
            {
                if (YamlSource.Key(keyNode) == "sources" && valueNode is YamlMappingNode sources)
                {
                    foreach (var (_, sourceNode) in sources.Children)
                    {
                        if (sourceNode is not YamlMappingNode settings)
                            continue;
                        foreach (var (settingKey, settingValue) in settings.Children)
                            if (YamlSource.Key(settingKey) == "type")
                                NoVariables(settingValue);
                    }
                }
                else
                    NoVariables(valueNode);
            }
        }

        private void NoVariables(YamlNode node)
        {
            switch (node)
            {
                case YamlScalarNode scalar when EnvFile.ContainsVariable(scalar.Value ?? ""):
                    source.Error(node, "${…} can only be used in sources, so secrets can't end up in events or notifications");
                    break;
                case YamlMappingNode mapping:
                    foreach (var (key, value) in mapping.Children)
                    {
                        NoVariables(key);
                        NoVariables(value);
                    }
                    break;
                case YamlSequenceNode sequence:
                    foreach (var item in sequence.Children)
                        NoVariables(item);
                    break;
            }
        }

        // --- sources ---

        private void ReadSources(YamlNode sourcesNode)
        {
            if (source.Mapping(sourcesNode, "sources") is not { } sources)
                return;

            foreach (var (nameNode, valueNode) in sources.Children)
            {
                var name = YamlSource.Key(nameNode);
                if (!CheckName(nameNode, name, "source") || source.Mapping(valueNode, $"source '{name}'") is not { } settings)
                    continue;

                var typeNode = settings.Children.FirstOrDefault(c => YamlSource.Key(c.Key) == "type").Value;
                if (typeNode is null)
                {
                    source.Error(nameNode, $"source '{name}' has no 'type' (one of: {string.Join(", ", SourceTypes.Public)})");
                    continue;
                }
                if (source.Scalar(typeNode, "type") is not { } typeScalar)
                    continue;
                if (!SourceTypes.All.TryGetValue(typeScalar.Value ?? "", out var type) || (type.Internal && !builtIn))
                {
                    source.Error(typeNode, $"unknown source type '{typeScalar.Value}' (available: {string.Join(", ", SourceTypes.Public)})");
                    continue;
                }

                var values = new Dictionary<string, SettingValue>(StringComparer.Ordinal);
                YamlNode? emitsNode = null;
                foreach (var (settingNode, settingValue) in settings.Children)
                {
                    var setting = YamlSource.Key(settingNode);
                    if (setting == "type")
                        continue;
                    if (setting == "emits")
                    {
                        emitsNode = settingValue;
                        continue;
                    }
                    if (!type.Settings.TryGetValue(setting, out var kind))
                    {
                        source.Error(settingNode, type.Settings.Count == 0
                            ? $"a {type.Name} source has no settings"
                            : $"a {type.Name} source has no setting '{setting}' (it has: {string.Join(", ", type.Settings.Keys)})");
                        continue;
                    }
                    if (ReadSetting(settingValue, setting, kind) is { } value)
                        values[setting] = value;
                }

                var missingSetting = false;
                foreach (var required in type.Required ?? [])
                {
                    if (values.TryGetValue(required, out var given) && !string.IsNullOrEmpty(given.Text))
                        continue;
                    source.Error(nameNode, required == "token"
                        ? $"a {type.Name} source needs a token, e.g. token: ${{{name.ToUpperInvariant()}_TOKEN}} with the value in the plugin's .env"
                        : $"a {type.Name} source needs '{required}'");
                    missingSetting = true;
                }
                if (missingSetting)
                    continue;

                if (emitsNode is null)
                {
                    source.Error(nameNode, $"source '{name}' has no 'emits': list the outputs you want to use");
                    continue;
                }

                var outputs = ReadOutputs(name, type, emitsNode);
                if (outputs is null)
                    continue;
                if (type.SingleOutput && outputs.Count != 1)
                {
                    source.Error(emitsNode, $"a {type.Name} source has exactly one output");
                    continue;
                }

                _sources[name] = new SourceDefinition { Name = name, Type = type.Name, Settings = values, Outputs = outputs };
            }
        }

        private SettingValue? ReadSetting(YamlNode node, string setting, SettingKind kind)
        {
            string Substitute(YamlNode at, string text) =>
                EnvFile.Substitute(text, variables, message => source.Error(at, message));

            if (kind == SettingKind.Text)
                return source.Scalar(node, setting) is { } scalar
                    ? new SettingValue(Substitute(node, scalar.Value ?? ""), null, source.Position(node))
                    : null;

            if (node is not YamlSequenceNode sequence)
            {
                source.Error(node, $"{setting} must be a list, e.g. {setting}: [\"jellyfin\", \"immich*\"]");
                return null;
            }
            var items = new List<string>();
            foreach (var item in sequence.Children)
                if (source.Scalar(item, $"an entry of {setting}") is { } scalar)
                    items.Add(Substitute(item, scalar.Value ?? ""));
            return new SettingValue(null, items, source.Position(node));
        }

        private Dictionary<string, OutputDefinition>? ReadOutputs(string sourceName, SourceTypeInfo type, YamlNode emitsNode)
        {
            if (source.Mapping(emitsNode, "emits") is not { } emits)
                return null;

            var outputs = new Dictionary<string, OutputDefinition>(StringComparer.Ordinal);
            foreach (var (outputNode, outputValue) in emits.Children)
            {
                var outputName = YamlSource.Key(outputNode);
                if (!CheckName(outputNode, outputName, "output"))
                    continue;
                if (type.FixedOutputs is { } fixedOutputs && !fixedOutputs.Contains(outputName))
                {
                    source.Error(outputNode, $"a {type.Name} source has no output '{outputName}' (it has: {string.Join(", ", fixedOutputs)})");
                    continue;
                }
                if (source.Mapping(outputValue, $"output '{outputName}'") is not { } outputSettings)
                    continue;

                YamlNode? keyNode = null;
                var settings = new Dictionary<string, SettingValue>(StringComparer.Ordinal);
                var data = new List<(string, Expr)>();
                var fields = new Dictionary<string, StaticType>(StringComparer.Ordinal);

                foreach (var (settingNode, settingValue) in outputSettings.Children)
                {
                    switch (YamlSource.Key(settingNode))
                    {
                        case "key":
                            keyNode = settingValue;
                            break;
                        case "data":
                            if (type.RawVariable is null)
                            {
                                source.Error(settingNode, $"a {type.Name} source has no data to map");
                                break;
                            }
                            if (source.Mapping(settingValue, "data") is not { } dataNode)
                                break;
                            foreach (var (fieldNode, expressionNode) in dataNode.Children)
                            {
                                var fieldName = YamlSource.Key(fieldNode);
                                if (!CheckName(fieldNode, fieldName, "field"))
                                    continue;
                                if (fieldName is "key" or "time" or "duration")
                                {
                                    source.Error(fieldNode, $"'{fieldName}' is set automatically and can't be a field name here");
                                    continue;
                                }
                                if (ParseExpression(expressionNode, $"field '{fieldName}'", substitute: true) is not { } expression)
                                    continue;

                                var scope = new Scope(this, windows: false);
                                scope.Names[type.RawVariable] = StaticType.Any;
                                var result = Check(expression, scope, condition: false);
                                data.Add((fieldName, expression));
                                fields[fieldName] = result.Type;
                            }
                            break;
                        case var setting when type.OutputSettings?.Contains(setting) == true:
                            if (ReadSetting(settingValue, setting, SettingKind.Text) is not { } value)
                                break;
                            if (type.CheckOutputSetting?.Invoke(setting, value.Text!) is { } invalid)
                                source.Error(settingValue, invalid);
                            else
                                settings[setting] = value;
                            break;
                        default:
                            var allowed = new List<string>(type.OutputSettings ?? []);
                            if (type.RawVariable is not null)
                                allowed.AddRange(["key", "data"]);
                            source.Error(settingNode, allowed.Count == 0
                                ? $"a {type.Name} output has no settings, write {outputName}: {{}}"
                                : $"a {type.Name} output has {string.Join(" and ", allowed.Select(a => $"'{a}'"))}, not '{YamlSource.Key(settingNode)}'");
                            break;
                    }
                }

                var missing = (type.OutputSettings ?? []).Where(s => !outputSettings.Children.Keys.Any(k => YamlSource.Key(k) == s)).ToList();
                foreach (var setting in missing)
                    source.Error(outputNode, setting == "cron"
                        ? $"output '{outputName}' needs a schedule, e.g. cron: \"0 8 * * *\" (every day at 08:00)"
                        : $"output '{outputName}' needs '{setting}'");

                // The key: an expression over the data fields, e.g. a field name or a fixed '"text"' (spec 3)
                Expr? key = null;
                if (keyNode is not null && ParseExpression(keyNode, "key", substitute: true) is { } keyExpression)
                {
                    var dataFields = fields.Keys.ToList();
                    var keyScope = new Scope(this, windows: false)
                    {
                        Explainer = name =>
                            $"unknown name '{name}'{Checker.Suggest(name, dataFields)}: the key is an expression over the output's data fields "
                            + $"({(dataFields.Count == 0 ? "it has none" : string.Join(", ", dataFields))}); for a fixed key write key: '\"{name}\"'",
                    };
                    foreach (var (fieldName, fieldType) in fields)
                        keyScope.Names[fieldName] = fieldType;
                    Check(keyExpression, keyScope, condition: false);
                    key = keyExpression;
                }

                fields["key"] = StaticType.String;
                fields["time"] = StaticType.Time;
                outputs[outputName] = new OutputDefinition
                {
                    Source = sourceName,
                    Name = outputName,
                    Key = key,
                    Settings = settings,
                    Data = data,
                    Type = StaticType.Record(fields),
                };
            }
            return outputs;
        }

        // --- events: syntax ---

        private void ReadEvents(YamlNode eventsNode)
        {
            if (source.Mapping(eventsNode, "events") is not { } events)
                return;

            foreach (var (nameNode, valueNode) in events.Children)
            {
                var name = YamlSource.Key(nameNode);
                if (!CheckName(nameNode, name, "event"))
                    continue;
                if (_sources.ContainsKey(name))
                {
                    source.Error(nameNode, $"'{name}' is already the name of a source; events and sources need different names");
                    continue;
                }

                var syntax = new EventSyntax
                {
                    Name = name,
                    KeyNode = nameNode,
                    Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name + "\n" + source.Text(valueNode)))),
                };
                var errorsBefore = source.Errors.Count;

                try
                {
                    if (valueNode is YamlScalarNode)
                        ReadInline(syntax, valueNode);
                    else if (valueNode is YamlMappingNode block)
                        ReadBlock(syntax, nameNode, block);
                    else
                        source.Error(valueNode, $"event '{name}' must be a definition (on …) or a set of keys, not a list");
                }
                catch (LanguageException e)
                {
                    source.Error(e);
                }

                syntax.Broken = source.Errors.Count > errorsBefore;
                _events.Add(syntax);
                _eventsByName[name] = syntax;
            }
        }

        private void ReadInline(EventSyntax syntax, YamlNode node)
        {
            if (source.Scalar(node, $"event '{syntax.Name}'") is not { } scalar)
                return;

            var (origin, continuation) = source.Origin(scalar);
            var statement = Parser.ParseEventStatement(scalar.Value ?? "", origin, continuation);
            syntax.Severity = statement.Severity is { } severity ? Enum.Parse<Severity>(severity, ignoreCase: true) : null;
            syntax.TriggerRefs = statement.On.Triggers;
            syntax.Condition = statement.On.Condition;
            syntax.Data = statement.On.Data;
            syntax.Message = statement.Message;
            syntax.End = statement.End;
        }

        private void ReadBlock(EventSyntax syntax, YamlNode nameNode, YamlMappingNode block)
        {
            YamlNode? ifNode = null, dataNode = null;
            var hasOn = false;

            foreach (var (keyNode, valueNode) in block.Children)
            {
                var key = YamlSource.Key(keyNode);
                switch (key)
                {
                    case "severity":
                        if (source.Scalar(valueNode, "severity") is not { } severity)
                            break;
                        if (!Parser.Severities.Contains(severity.Value))
                            source.Error(valueNode, "severity must be debug, info, warning or critical");
                        else
                            syntax.Severity = Enum.Parse<Severity>(severity.Value!, ignoreCase: true);
                        break;
                    case "on":
                        if (source.Scalar(valueNode, "on") is not { } on)
                            break;
                        var (origin, continuation) = source.Origin(on);
                        var clause = Parser.ParseOnClause(on.Value ?? "", origin, continuation);
                        syntax.TriggerRefs = clause.Triggers;
                        syntax.Condition = clause.Condition;
                        syntax.Data = clause.Data;
                        hasOn = true;
                        break;
                    case "if":
                        ifNode = valueNode;
                        break;
                    case "data":
                        dataNode = valueNode;
                        break;
                    case "message":
                        if (source.Scalar(valueNode, "message") is { } message)
                        {
                            var (messageOrigin, messageContinuation) = source.Origin(message);
                            syntax.Message = new MessageText(message.Value ?? "", messageOrigin, messageContinuation);
                        }
                        break;
                    case "end":
                        syntax.End = ReadEnd(valueNode);
                        break;
                    default:
                        source.Error(keyNode, $"unknown key '{key}' (an event has severity, on, if, data, message and end)");
                        break;
                }
            }

            if (!hasOn)
            {
                source.Error(nameNode, $"event '{syntax.Name}' has no 'on'");
                return;
            }

            if (ifNode is not null)
            {
                if (syntax.Condition is not null)
                    source.Error(ifNode, "the condition is given twice: in 'on:' (after 'if') and as 'if:'; keep one");
                else
                    syntax.Condition = ParseExpression(ifNode, "if");
            }

            if (dataNode is not null)
            {
                if (syntax.Data is not null)
                    source.Error(dataNode, "the data is given twice: in 'on:' (after '->') and as 'data:'; keep one");
                else
                    syntax.Data = ReadData(dataNode);
            }
        }

        private DataSpec? ReadData(YamlNode node)
        {
            if (node is YamlScalarNode)
            {
                if (source.Scalar(node, "data") is not { } scalar)
                    return null;
                var (origin, continuation) = source.Origin(scalar);
                return Parser.ParseDataSpec(scalar.Value ?? "", origin, continuation);
            }

            if (source.Mapping(node, "data") is not { } mapping)
                return null;

            var fields = new List<DataField>();
            foreach (var (fieldNode, valueNode) in mapping.Children)
            {
                var field = YamlSource.Key(fieldNode);
                if (ParseExpression(valueNode, $"field '{field}'") is { } value)
                    fields.Add(new DataField(field, value, source.Position(fieldNode)));
            }
            return new DataSpec(false, fields, source.Position(node));
        }

        private EndClause? ReadEnd(YamlNode node)
        {
            if (node is YamlScalarNode)
            {
                if (source.Scalar(node, "end") is not { } scalar)
                    return null;
                var (origin, continuation) = source.Origin(scalar);
                return Parser.ParseEndClause(scalar.Value ?? "", origin, continuation);
            }

            if (source.Mapping(node, "end") is not { } mapping)
                return null;

            IReadOnlyList<TriggerRef>? triggers = null;
            Expr? condition = null;
            MessageText? message = null;
            foreach (var (keyNode, valueNode) in mapping.Children)
            {
                switch (YamlSource.Key(keyNode))
                {
                    case "on":
                        if (source.Scalar(valueNode, "on") is { } on)
                        {
                            var (origin, continuation) = source.Origin(on);
                            triggers = Parser.ParseTriggers(on.Value ?? "", origin, continuation);
                        }
                        break;
                    case "if":
                        condition = ParseExpression(valueNode, "if");
                        break;
                    case "message":
                        if (source.Scalar(valueNode, "message") is { } text)
                        {
                            var (origin, continuation) = source.Origin(text);
                            message = new MessageText(text.Value ?? "", origin, continuation);
                        }
                        break;
                    default:
                        source.Error(keyNode, $"unknown key '{YamlSource.Key(keyNode)}' ('end' has on, if and message)");
                        break;
                }
            }

            if (triggers is null)
            {
                source.Error(node, "'end' has no 'on'");
                return null;
            }
            return new EndClause(triggers, condition, message, source.Position(node));
        }

        // substitute: ${…} from the .env is pasted in before parsing (only in sources, spec 2). Positions
        // after a substituted variable are then shifted by the difference in length.
        private Expr? ParseExpression(YamlNode node, string what, bool substitute = false)
        {
            if (source.Scalar(node, what) is not { } scalar)
                return null;
            var text = scalar.Value ?? "";
            if (substitute)
                text = EnvFile.Substitute(text, variables, message => source.Error(node, message));
            try
            {
                var (origin, continuation) = source.Origin(scalar);
                return Parser.ParseExpression(text, origin, continuation);
            }
            catch (LanguageException e)
            {
                source.Error(e);
                return null;
            }
        }

        // --- events: names, loops, types ---

        private void ResolveTriggers(EventSyntax syntax)
        {
            var errorsBefore = source.Errors.Count;
            foreach (var reference in syntax.TriggerRefs)
                if (ResolveTrigger(reference) is { } trigger && !syntax.Triggers.Contains(trigger))
                    syntax.Triggers.Add(trigger);

            if (syntax.End is { } end)
                foreach (var reference in end.Triggers)
                    if (ResolveTrigger(reference) is { } trigger && !syntax.EndTriggers.Contains(trigger))
                        syntax.EndTriggers.Add(trigger);

            if (source.Errors.Count > errorsBefore)
                syntax.Broken = true;
        }

        private Trigger? ResolveTrigger(TriggerRef reference)
        {
            if (reference.Source is { } sourceName)
            {
                if (!_sources.TryGetValue(sourceName, out var sourceDefinition))
                {
                    source.Error(reference.Position, _eventsByName.ContainsKey(sourceName)
                        ? $"'{sourceName}' is an event; events are used by their name alone, without '.{reference.Name}'"
                        : $"unknown source '{sourceName}'{Checker.Suggest(sourceName, _sources.Keys)}");
                    return null;
                }
                if (!sourceDefinition.Outputs.ContainsKey(reference.Name))
                {
                    source.Error(reference.Position,
                        $"source '{sourceName}' has no output '{reference.Name}' (it has: {string.Join(", ", sourceDefinition.Outputs.Keys)})");
                    return null;
                }
                return new Trigger(sourceName, reference.Name);
            }

            if (_eventsByName.ContainsKey(reference.Name))
                return new Trigger(null, reference.Name);

            source.Error(reference.Position, _sources.TryGetValue(reference.Name, out var named)
                ? $"'{reference.Name}' is a source; use one of its outputs, e.g. {reference.Name}.{named.Outputs.Keys.FirstOrDefault() ?? "…"}"
                : $"unknown event '{reference.Name}'{Checker.Suggest(reference.Name, _eventsByName.Keys)}");
            return null;
        }

        // Events triggering each other in a loop would never stop (spec 5.7). Only `on` counts: an `end`
        // closes a state, it doesn't fire the event again.
        private void CheckCycles()
        {
            var state = new Dictionary<string, int>(); // 1 = visiting, 2 = done
            var path = new List<string>();
            var reported = new HashSet<string>();

            void Visit(EventSyntax syntax)
            {
                state[syntax.Name] = 1;
                path.Add(syntax.Name);
                foreach (var trigger in syntax.Triggers.Where(t => !t.IsOutput))
                {
                    var next = _eventsByName[trigger.Name];
                    switch (state.GetValueOrDefault(next.Name))
                    {
                        case 1:
                            var loop = path.Skip(path.IndexOf(next.Name)).Append(next.Name).ToList();
                            if (loop.Take(loop.Count - 1).Any(reported.Add))
                            {
                                source.Error(next.KeyNode, $"these events trigger each other in a loop: {string.Join(" → ", loop)}");
                                foreach (var name in loop)
                                    _eventsByName[name].Broken = true;
                            }
                            break;
                        case 0:
                            Visit(next);
                            break;
                    }
                }
                path.RemoveAt(path.Count - 1);
                state[syntax.Name] = 2;
            }

            foreach (var syntax in _events.Where(e => !e.Broken && !state.ContainsKey(e.Name)))
                Visit(syntax);
        }

        // Type of an event for first()/last(); Any while that event's own type is still being worked out
        public StaticType? EventTypeForWindow(string name) =>
            _eventsByName.TryGetValue(name, out var syntax)
                ? syntax.Broken ? StaticType.Any : ResolveType(name)
                : null;

        private StaticType TriggerType(Trigger trigger) => trigger.IsOutput
            ? _sources[trigger.Source!].Outputs[trigger.Name].Type
            : ResolveType(trigger.Name);

        // The record type of an event: its data fields (from `*` and explicit fields) plus key and time.
        // Checks the data expressions on the way.
        private StaticType ResolveType(string name)
        {
            if (_types.TryGetValue(name, out var known))
                return known;
            if (!_resolving.Add(name))
                return StaticType.Any;

            var syntax = _eventsByName[name];
            var fields = new Dictionary<string, StaticType>(StringComparer.Ordinal);

            if (syntax.Data is { } data && !syntax.Broken)
            {
                if (data.PassThrough)
                {
                    foreach (var trigger in syntax.Triggers)
                    {
                        if (TriggerType(trigger).Fields is not { } triggerFields)
                            continue;
                        foreach (var (field, type) in triggerFields)
                        {
                            if (field is "key" or "time")
                                continue;
                            fields[field] = fields.TryGetValue(field, out var existing) && existing.Kind != type.Kind
                                ? StaticType.Any
                                : type;
                        }
                    }
                }

                var scope = TriggerScope(syntax, syntax.Triggers);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var field in data.Fields)
                {
                    if (!seen.Add(field.Name))
                    {
                        source.Error(field.Position, $"the field '{field.Name}' is given twice");
                        continue;
                    }
                    if (field.Name != "key" && (!NamePattern().IsMatch(field.Name) || Parser.IsKeyword(field.Name)))
                    {
                        source.Error(field.Position, $"'{field.Name}' isn't a valid field name (lowercase letters, digits and _)");
                        continue;
                    }
                    if (field.Name is "time" or "duration")
                    {
                        source.Error(field.Position, $"'{field.Name}' is set automatically and can't be a field name");
                        continue;
                    }
                    var result = Check(field.Value, scope, condition: false);
                    syntax.DataDelay = Max(syntax.DataDelay, result.Delay);
                    if (field.Name != "key")
                        fields[field.Name] = result.Type;
                }
            }

            fields["key"] = StaticType.String;
            fields["time"] = StaticType.Time;
            var recordType = StaticType.Record(fields);
            _types[name] = recordType;
            _resolving.Remove(name);
            return recordType;
        }

        // Names visible in an event's condition and data: its triggers (spec 5.4)
        private Scope TriggerScope(EventSyntax syntax, IReadOnlyList<Trigger> triggers)
        {
            var scope = new Scope(this, windows: true)
            {
                Explainer = name => (_eventsByName.ContainsKey(name) || _sources.ContainsKey(name)) && name != syntax.Name
                    ? $"'{name}' isn't a trigger here, so it can't be read; only the triggers after 'on' can " +
                      "(look at other events with within, count, first or last)"
                    : null
            };

            foreach (var group in triggers.Where(t => t.IsOutput).GroupBy(t => t.Source!))
                scope.Names[group.Key] = StaticType.Record(group.ToDictionary(t => t.Name, TriggerType));
            foreach (var trigger in triggers.Where(t => !t.IsOutput))
                scope.Names[trigger.Name] = TriggerType(trigger);
            return scope;
        }

        // Names visible in messages: the event's own data, key and time (and duration when it ends)
        private Scope MessageScope(EventSyntax syntax, bool ending)
        {
            var scope = new Scope(this, windows: true);
            if (_types[syntax.Name].Fields is { } fields)
                foreach (var (field, type) in fields)
                    scope.Names[field] = type;
            if (ending)
                scope.Names["duration"] = StaticType.Duration;
            return scope;
        }

        private CheckResult Check(Expr expr, Scope scope, bool condition)
        {
            var result = condition ? Checker.CheckCondition(expr, scope) : Checker.Check(expr, scope);
            source.Report(result.Errors);
            _windows.AddRange(result.Windows);
            return result;
        }

        private (Template? Template, TimeSpan Delay) CheckMessage(MessageText? text, Scope scope)
        {
            if (text is null)
                return (null, TimeSpan.Zero);
            try
            {
                var template = Template.Parse(text);
                var delay = TimeSpan.Zero;
                foreach (var expression in template.Expressions)
                    delay = Max(delay, Check(expression, scope, condition: false).Delay);
                return (template, delay);
            }
            catch (LanguageException e)
            {
                source.Error(e);
                return (null, TimeSpan.Zero);
            }
        }

        private EventDefinition CheckEvent(EventSyntax syntax)
        {
            var delay = syntax.DataDelay;
            if (syntax.Condition is { } condition)
                delay = Max(delay, Check(condition, TriggerScope(syntax, syntax.Triggers), condition: true).Delay);

            if (syntax.Severity is { } severity && severity != Severity.Debug && syntax.Message is null)
                source.Error(syntax.KeyNode, $"'{syntax.Name}' has a severity, so it needs a message (that's what a notification shows)");

            var (message, messageDelay) = CheckMessage(syntax.Message, MessageScope(syntax, ending: false));
            delay = Max(delay, messageDelay);

            EndDefinition? end = null;
            if (syntax.End is { } endClause)
            {
                var endDelay = TimeSpan.Zero;
                if (endClause.Condition is { } endCondition)
                    endDelay = Check(endCondition, TriggerScope(syntax, syntax.EndTriggers), condition: true).Delay;
                var (endMessage, endMessageDelay) = CheckMessage(endClause.Message, MessageScope(syntax, ending: true));
                end = new EndDefinition
                {
                    Triggers = syntax.EndTriggers,
                    Condition = endClause.Condition,
                    Delay = Max(endDelay, endMessageDelay),
                    Message = endMessage,
                };
            }

            return new EventDefinition
            {
                Name = syntax.Name,
                Severity = syntax.Severity,
                Triggers = syntax.Triggers,
                Condition = syntax.Condition,
                Delay = delay,
                Data = new DataPlan(syntax.Data?.PassThrough ?? false,
                    syntax.Data?.Fields.Select(f => (f.Name, f.Value)).ToList() ?? []),
                Message = message,
                End = end,
                Type = _types[syntax.Name],
                Hash = syntax.Hash,
            };
        }

        // --- notifications ---

        private sealed record Overrides(
            Dictionary<Severity, NotificationChanges> BySeverity,
            Dictionary<string, NotificationChanges> ByEvent);

        private Overrides ReadNotifications(YamlNode node)
        {
            var overrides = new Overrides(new(), new(StringComparer.Ordinal));
            if (source.Mapping(node, "notifications") is not { } entries)
                return overrides;

            foreach (var (keyNode, valueNode) in entries.Children)
            {
                var key = YamlSource.Key(keyNode);
                if (key is "info" or "warning" or "critical")
                {
                    if (Notifications.ParseEntry(source, valueNode, key, allowEnd: true) is { } changes)
                        overrides.BySeverity[Enum.Parse<Severity>(key, ignoreCase: true)] = changes;
                    continue;
                }
                if (key == "debug")
                {
                    source.Error(keyNode, "debug events never notify, so they have no notification settings");
                    continue;
                }
                if (!_eventsByName.TryGetValue(key, out var syntax))
                {
                    source.Error(keyNode, $"unknown event '{key}'{Checker.Suggest(key, _eventsByName.Keys)} " +
                                          "(entries here are info, warning, critical or an event name)");
                    continue;
                }
                if (syntax.Severity is null or Severity.Debug)
                {
                    source.Error(keyNode, $"'{key}' {(syntax.Severity is null ? "has no severity" : "is debug")}, so it never notifies");
                    continue;
                }
                if (Notifications.ParseEntry(source, valueNode, key, allowEnd: syntax.End is not null) is { } eventChanges)
                    overrides.ByEvent[key] = eventChanges;
            }
            return overrides;
        }

        // Per setting, the most specific wins: event entry, then the plugin's severity entry, then the defaults
        private NotificationSettings? ResolveNotifications(EventSyntax syntax, Overrides? overrides)
        {
            if (syntax.Severity is not { } severity || severity == Severity.Debug)
                return null;

            var settings = defaults[severity];
            if (overrides?.BySeverity.GetValueOrDefault(severity) is { } bySeverity)
                settings = Notifications.Apply(settings, bySeverity);
            if (overrides?.ByEvent.GetValueOrDefault(syntax.Name) is { } byEvent)
                settings = Notifications.Apply(settings, byEvent);
            return settings;
        }

        private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    }
}
