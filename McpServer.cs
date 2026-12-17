using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TodoList;

/// <summary>
/// A Model Context Protocol server over stdio (newline-delimited JSON-RPC 2.0), started with `Ticky.exe --mcp`.
/// It edits the same state.json as the app; a running Ticky window picks the changes up immediately.
/// </summary>
internal static class McpServer
{
    private const string FallbackProtocolVersion = "2025-06-18";

    private static readonly JsonSerializerOptions WireOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const string Instructions = """
        Ticky is the user's small always-on-top Windows todo list. Todos are grouped into projects (shown as tabs).
        Call list_projects / list_todos first: every todo and project has an id, and the other tools take those ids.
        A project can be given by id or by exact name; when omitted, the project the user currently has open is used.
        Separators are section headers inside a project's list; the todos below a separator belong to that section.
        Changes are saved immediately and appear live in the user's Ticky window.
        """;

    private static readonly JsonArray Tools = (JsonArray)JsonNode.Parse("""
        [
          {
            "name": "list_projects",
            "description": "List all projects (tabs) with their ids, todo counts, and which one is open in the app.",
            "inputSchema": { "type": "object", "properties": {}, "additionalProperties": false }
          },
          {
            "name": "list_todos",
            "description": "List the todos and separators of a project in display order, with ids and done state.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "project": { "type": "string", "description": "Project id or exact name. Defaults to the project open in the app." },
                "include_done": { "type": "boolean", "description": "Include completed todos. Default true." }
              },
              "additionalProperties": false
            }
          },
          {
            "name": "add_todos",
            "description": "Add one or more todos to a project, in the given order. Appends to the end unless after_id or at_start is given.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "texts": { "type": "array", "items": { "type": "string" }, "minItems": 1, "description": "Todo texts to add." },
                "project": { "type": "string", "description": "Project id or exact name. Defaults to the project open in the app." },
                "after_id": { "type": "string", "description": "Insert right after this todo or separator id (e.g. to put todos under a separator)." },
                "at_start": { "type": "boolean", "description": "Insert at the top of the list." }
              },
              "required": ["texts"],
              "additionalProperties": false
            }
          },
          {
            "name": "add_separator",
            "description": "Add a separator (section header) to a project. Appends to the end unless after_id or at_start is given.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "title": { "type": "string", "description": "Section title. Empty for a plain line." },
                "project": { "type": "string", "description": "Project id or exact name. Defaults to the project open in the app." },
                "after_id": { "type": "string", "description": "Insert right after this todo or separator id." },
                "at_start": { "type": "boolean", "description": "Insert at the top of the list." }
              },
              "additionalProperties": false
            }
          },
          {
            "name": "update_todo",
            "description": "Change a todo's text or done state, or a separator's title.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "id": { "type": "string", "description": "Todo or separator id." },
                "text": { "type": "string", "description": "New todo text, or new separator title." },
                "done": { "type": "boolean", "description": "Mark the todo done (true) or not done (false)." }
              },
              "required": ["id"],
              "additionalProperties": false
            }
          },
          {
            "name": "set_todos_done",
            "description": "Mark several todos done or not done at once.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "ids": { "type": "array", "items": { "type": "string" }, "minItems": 1 },
                "done": { "type": "boolean" }
              },
              "required": ["ids", "done"],
              "additionalProperties": false
            }
          },
          {
            "name": "delete_todos",
            "description": "Delete todos or separators by id.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "ids": { "type": "array", "items": { "type": "string" }, "minItems": 1 }
              },
              "required": ["ids"],
              "additionalProperties": false
            }
          },
          {
            "name": "move_todos",
            "description": "Move todos or separators, keeping their relative order, to another project or to a new position in the same project. Appends to the end unless after_id or at_start is given.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "ids": { "type": "array", "items": { "type": "string" }, "minItems": 1 },
                "to_project": { "type": "string", "description": "Target project id or exact name. Defaults to each item's current project (reorder)." },
                "after_id": { "type": "string", "description": "Place right after this todo or separator id in the target project." },
                "at_start": { "type": "boolean", "description": "Place at the top of the target project." }
              },
              "required": ["ids"],
              "additionalProperties": false
            }
          },
          {
            "name": "create_project",
            "description": "Create a new project (tab).",
            "inputSchema": {
              "type": "object",
              "properties": { "name": { "type": "string" } },
              "required": ["name"],
              "additionalProperties": false
            }
          },
          {
            "name": "rename_project",
            "description": "Rename a project.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "project": { "type": "string", "description": "Project id or exact name." },
                "name": { "type": "string", "description": "New name." }
              },
              "required": ["project", "name"],
              "additionalProperties": false
            }
          },
          {
            "name": "delete_project",
            "description": "Delete a project. Refuses if it still has items unless force is true, and the last remaining project can't be deleted.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "project": { "type": "string", "description": "Project id or exact name." },
                "force": { "type": "boolean", "description": "Also delete the project's todos." }
              },
              "required": ["project"],
              "additionalProperties": false
            }
          }
        ]
        """)!;

    public static async Task RunAsync()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        while (await input.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonNode? response;
            try
            {
                response = HandleMessage(JsonNode.Parse(line));
            }
            catch (JsonException)
            {
                response = ErrorResponse(null, -32700, "Parse error");
            }

            if (response is not null)
            {
                await output.WriteAsync(response.ToJsonString(WireOptions) + "\n");
            }
        }
    }

    private static JsonNode? HandleMessage(JsonNode? message)
    {
        if (message is not JsonObject request || request["method"]?.GetValue<string>() is not { } method)
        {
            return null; // Responses to our (nonexistent) requests, or junk.
        }

        var id = request["id"]?.DeepClone();
        if (id is null)
        {
            return null; // Notification, e.g. notifications/initialized.
        }

        var parameters = request["params"] as JsonObject;
        try
        {
            JsonNode result = method switch
            {
                "initialize" => Initialize(parameters),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = Tools.DeepClone() },
                "tools/call" => CallTool(parameters),
                _ => throw new RpcException(-32601, $"Method not found: {method}")
            };

            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        catch (RpcException ex)
        {
            return ErrorResponse(id, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            return ErrorResponse(id, -32603, ex.Message);
        }
    }

    private static JsonObject Initialize(JsonObject? parameters)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return new JsonObject
        {
            ["protocolVersion"] = parameters?["protocolVersion"]?.GetValue<string>() ?? FallbackProtocolVersion,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "ticky",
                ["title"] = "Ticky",
                ["version"] = version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}"
            },
            ["instructions"] = Instructions
        };
    }

    private static JsonObject CallTool(JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? throw new RpcException(-32602, "Missing tool name");
        var args = parameters["arguments"] as JsonObject ?? [];

        Func<JsonObject, JsonNode> handler = name switch
        {
            "list_projects" => ListProjects,
            "list_todos" => ListTodos,
            "add_todos" => AddTodos,
            "add_separator" => AddSeparator,
            "update_todo" => UpdateTodo,
            "set_todos_done" => SetTodosDone,
            "delete_todos" => DeleteTodos,
            "move_todos" => MoveTodos,
            "create_project" => CreateProject,
            "rename_project" => RenameProject,
            "delete_project" => DeleteProject,
            _ => throw new RpcException(-32602, $"Unknown tool: {name}")
        };

        try
        {
            var result = handler(args);
            return ToolResult(result.ToJsonString(WireOptions), isError: false);
        }
        catch (ToolException ex)
        {
            return ToolResult(ex.Message, isError: true);
        }
        catch (InvalidOperationException ex)
        {
            // JsonNode.GetValue on an argument of the wrong type.
            return ToolResult($"Invalid arguments: {ex.Message}", isError: true);
        }
    }

    private static JsonObject ToolResult(string text, bool isError)
    {
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = isError
        };
    }

    private static JsonObject ErrorResponse(JsonNode? id, int code, string message)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        };
    }

    // ---- State access ----

    private static JsonNode Read(Func<AppState, JsonNode> query)
    {
        return StateStore.WithLock(() =>
        {
            var json = StateStore.ReadText();
            var state = StateStore.Parse(json, out var changed);
            if (changed && json is not null)
            {
                StateStore.WriteText(StateStore.Serialize(state)); // Keep newly assigned ids stable.
            }

            return query(state);
        });
    }

    private static JsonNode Update(Func<AppState, JsonNode> mutate)
    {
        return StateStore.WithLock(() =>
        {
            var state = StateStore.Parse(StateStore.ReadText(), out _);
            var result = mutate(state);
            StateStore.WriteText(StateStore.Serialize(state));
            return result;
        });
    }

    // ---- Tools ----

    private static JsonNode ListProjects(JsonObject args)
    {
        return Read(state => new JsonObject
        {
            ["projects"] = new JsonArray(state.Projects!.Select(project => (JsonNode)new JsonObject
            {
                ["id"] = project.Id,
                ["name"] = project.Name,
                ["todo_count"] = project.Items.Count(item => !item.IsSeparator),
                ["done_count"] = project.Items.Count(item => !item.IsSeparator && item.IsDone),
                ["is_open_in_app"] = project.Id == state.SelectedProjectId
            }).ToArray())
        });
    }

    private static JsonNode ListTodos(JsonObject args)
    {
        var includeDone = OptionalBool(args, "include_done") ?? true;
        return Read(state =>
        {
            var project = ResolveProject(state, OptionalString(args, "project"));
            var items = project.Items.Where(item => includeDone || item.IsSeparator || !item.IsDone);
            return new JsonObject
            {
                ["project"] = ProjectSummary(project),
                ["items"] = new JsonArray(items.Select(item => (JsonNode)ItemJson(item)).ToArray())
            };
        });
    }

    private static JsonNode AddTodos(JsonObject args)
    {
        var texts = RequiredStringArray(args, "texts")
            .Select(text => text.Trim())
            .Where(text => text.Length > 0)
            .ToList();
        if (texts.Count == 0)
        {
            throw new ToolException("texts must contain at least one non-empty todo.");
        }

        return Update(state =>
        {
            var project = ResolveProject(state, OptionalString(args, "project"));
            var index = InsertIndex(project, OptionalString(args, "after_id"), OptionalBool(args, "at_start") == true);
            var added = new JsonArray();
            foreach (var text in texts)
            {
                var item = new TodoItem { Id = StateStore.NewId(), Text = text };
                project.Items.Insert(index++, item);
                added.Add(ItemJson(item));
            }

            return new JsonObject { ["project"] = ProjectSummary(project), ["added"] = added };
        });
    }

    private static JsonNode AddSeparator(JsonObject args)
    {
        return Update(state =>
        {
            var project = ResolveProject(state, OptionalString(args, "project"));
            var index = InsertIndex(project, OptionalString(args, "after_id"), OptionalBool(args, "at_start") == true);
            var separator = new TodoItem
            {
                Id = StateStore.NewId(),
                Kind = TodoItem.SeparatorKind,
                SeparatorTitle = OptionalString(args, "title")?.Trim() ?? string.Empty
            };
            project.Items.Insert(index, separator);
            return new JsonObject { ["project"] = ProjectSummary(project), ["added"] = ItemJson(separator) };
        });
    }

    private static JsonNode UpdateTodo(JsonObject args)
    {
        var id = RequiredString(args, "id");
        var text = OptionalString(args, "text");
        var done = OptionalBool(args, "done");
        if (text is null && done is null)
        {
            throw new ToolException("Give text and/or done to change.");
        }

        return Update(state =>
        {
            var (_, item) = FindItem(state, id);
            if (text is not null)
            {
                if (item.IsSeparator)
                {
                    item.SeparatorTitle = text.Trim();
                }
                else if (text.Trim().Length == 0)
                {
                    throw new ToolException("Todo text can't be empty.");
                }
                else
                {
                    item.Text = text.Trim();
                }
            }

            if (done is not null)
            {
                if (item.IsSeparator)
                {
                    throw new ToolException($"{id} is a separator and can't be marked done.");
                }

                item.IsDone = done.Value;
            }

            return new JsonObject { ["updated"] = ItemJson(item) };
        });
    }

    private static JsonNode SetTodosDone(JsonObject args)
    {
        var ids = RequiredStringArray(args, "ids");
        var done = OptionalBool(args, "done") ?? throw new ToolException("done is required.");
        return Update(state =>
        {
            var items = ids.Select(id => FindItem(state, id).Item).ToList();
            foreach (var item in items.Where(item => !item.IsSeparator))
            {
                item.IsDone = done;
            }

            return new JsonObject { ["updated"] = new JsonArray(items.Select(item => (JsonNode)ItemJson(item)).ToArray()) };
        });
    }

    private static JsonNode DeleteTodos(JsonObject args)
    {
        var ids = RequiredStringArray(args, "ids");
        return Update(state =>
        {
            var found = ids.Select(id => FindItem(state, id)).ToList();
            foreach (var (project, item) in found)
            {
                project.Items.Remove(item);
            }

            return new JsonObject { ["deleted"] = new JsonArray(found.Select(pair => (JsonNode)ItemJson(pair.Item)).ToArray()) };
        });
    }

    private static JsonNode MoveTodos(JsonObject args)
    {
        var ids = RequiredStringArray(args, "ids");
        var toProject = OptionalString(args, "to_project");
        var afterId = OptionalString(args, "after_id");
        var atStart = OptionalBool(args, "at_start") == true;

        return Update(state =>
        {
            var found = ids.Distinct().Select(id => FindItem(state, id)).ToList();
            var target = toProject is not null ? ResolveProject(state, toProject) : found[0].Project;
            if (toProject is null && found.Any(pair => !ReferenceEquals(pair.Project, target)))
            {
                throw new ToolException("The items are in different projects; give to_project.");
            }

            if (afterId is not null && found.Any(pair => pair.Item.Id == afterId))
            {
                throw new ToolException("after_id can't be one of the items being moved.");
            }

            // Keep the items' on-screen order, then take them out before working out the insert position.
            var ordered = found
                .OrderBy(pair => state.Projects!.IndexOf(pair.Project))
                .ThenBy(pair => pair.Project.Items.IndexOf(pair.Item))
                .ToList();
            foreach (var (project, item) in ordered)
            {
                project.Items.Remove(item);
            }

            var index = InsertIndex(target, afterId, atStart);
            foreach (var (_, item) in ordered)
            {
                target.Items.Insert(index++, item);
            }

            return new JsonObject
            {
                ["project"] = ProjectSummary(target),
                ["moved"] = new JsonArray(ordered.Select(pair => (JsonNode)ItemJson(pair.Item)).ToArray())
            };
        });
    }

    private static JsonNode CreateProject(JsonObject args)
    {
        var name = RequiredString(args, "name").Trim();
        if (name.Length == 0)
        {
            throw new ToolException("name can't be empty.");
        }

        return Update(state =>
        {
            var project = new TodoProject { Id = StateStore.NewId(), Name = name };
            state.Projects!.Add(project);
            return new JsonObject { ["created"] = ProjectSummary(project) };
        });
    }

    private static JsonNode RenameProject(JsonObject args)
    {
        var name = RequiredString(args, "name").Trim();
        if (name.Length == 0)
        {
            throw new ToolException("name can't be empty.");
        }

        return Update(state =>
        {
            var project = ResolveProject(state, RequiredString(args, "project"));
            project.Name = name;
            return new JsonObject { ["renamed"] = ProjectSummary(project) };
        });
    }

    private static JsonNode DeleteProject(JsonObject args)
    {
        var force = OptionalBool(args, "force") == true;
        return Update(state =>
        {
            var project = ResolveProject(state, RequiredString(args, "project"));
            if (state.Projects!.Count <= 1)
            {
                throw new ToolException("Can't delete the last project.");
            }

            if (project.Items.Count > 0 && !force)
            {
                throw new ToolException(
                    $"Project '{project.Name}' still has {project.Items.Count} items. Move them first, or pass force: true to delete them too.");
            }

            state.Projects.Remove(project);
            if (state.SelectedProjectId == project.Id)
            {
                state.SelectedProjectId = state.Projects[0].Id;
            }

            return new JsonObject { ["deleted"] = ProjectSummary(project) };
        });
    }

    // ---- Helpers ----

    private static TodoProject ResolveProject(AppState state, string? reference)
    {
        var projects = state.Projects!;
        if (string.IsNullOrWhiteSpace(reference))
        {
            return projects.FirstOrDefault(project => project.Id == state.SelectedProjectId) ?? projects[0];
        }

        reference = reference.Trim();
        return projects.FirstOrDefault(project => project.Id == reference)
            ?? projects.FirstOrDefault(project => string.Equals(project.Name, reference, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolException(
                $"No project '{reference}'. Projects: {string.Join(", ", projects.Select(project => $"{project.Name} ({project.Id})"))}");
    }

    private static (TodoProject Project, TodoItem Item) FindItem(AppState state, string id)
    {
        foreach (var project in state.Projects!)
        {
            var item = project.Items.FirstOrDefault(item => item.Id == id);
            if (item is not null)
            {
                return (project, item);
            }
        }

        throw new ToolException($"No todo or separator with id '{id}'. Call list_todos to get current ids.");
    }

    private static int InsertIndex(TodoProject project, string? afterId, bool atStart)
    {
        if (atStart)
        {
            return 0;
        }

        if (afterId is null)
        {
            return project.Items.Count;
        }

        var index = project.Items.ToList().FindIndex(item => item.Id == afterId);
        if (index < 0)
        {
            throw new ToolException($"after_id '{afterId}' is not in project '{project.Name}'.");
        }

        return index + 1;
    }

    private static JsonObject ProjectSummary(TodoProject project)
    {
        return new JsonObject { ["id"] = project.Id, ["name"] = project.Name };
    }

    private static JsonObject ItemJson(TodoItem item)
    {
        return item.IsSeparator
            ? new JsonObject { ["id"] = item.Id, ["type"] = "separator", ["title"] = item.SeparatorTitle }
            : new JsonObject { ["id"] = item.Id, ["type"] = "todo", ["text"] = item.Text, ["done"] = item.IsDone };
    }

    private static string? OptionalString(JsonObject args, string name)
    {
        return args[name] is JsonValue value ? value.GetValue<string>() : null;
    }

    private static string RequiredString(JsonObject args, string name)
    {
        return OptionalString(args, name) ?? throw new ToolException($"{name} is required.");
    }

    private static bool? OptionalBool(JsonObject args, string name)
    {
        return args[name] is JsonValue value ? value.GetValue<bool>() : null;
    }

    private static List<string> RequiredStringArray(JsonObject args, string name)
    {
        if (args[name] is not JsonArray array || array.Count == 0)
        {
            throw new ToolException($"{name} must be a non-empty array of strings.");
        }

        return array.Select(node => node?.GetValue<string>() ?? throw new ToolException($"{name} can't contain null.")).ToList();
    }

    private sealed class RpcException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    private sealed class ToolException(string message) : Exception(message);
}
