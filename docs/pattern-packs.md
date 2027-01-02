# Built-in data-flow pattern pack catalog

Dosai data-flow analysis always starts with an always-on baseline pattern set, then applies optional built-in packs selected by `--pattern-packs`, and finally merges user patterns from `--patterns`.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./src \
  --pattern-packs aspnet,data,filesystem \
  --o /tmp/dosai-dataflows.json
```

`--pattern-packs` defaults to `all`. `all` expands to:

```text
aspnet,data,filesystem,serialization,cloud,rpc,auth,crypto,grpc,messaging,ai,mcp,xss,xxe,injection,log,redos,template
```

User patterns passed with `--patterns` are merged after the selected built-in packs. See [Data-flow custom patterns](./dataflow-patterns.md) for the custom pattern file format.

## Selection model

| Input                         | Effective optional packs                                                                                                                                                   | Notes                                          |
| ----------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------- |
| omitted                       | `aspnet`, `data`, `filesystem`, `serialization`, `cloud`, `rpc`, `auth`, `crypto`, `grpc`, `messaging`, `ai`, `mcp`, `xss`, `xxe`, `injection`, `log`, `redos`, `template` | Default behavior.                              |
| `--pattern-packs all`         | all optional packs                                                                                                                                                         | Same as omitted.                               |
| `--pattern-packs aspnet,data` | `aspnet`, `data`                                                                                                                                                           | Always-on defaults still apply.                |
| `--pattern-packs crypto`      | `crypto`                                                                                                                                                                   | Adds crypto taint patterns on top of defaults. |

## Always-on baseline patterns

These patterns are always loaded before optional packs.

### Always-on sources

| Kind        | Match      | Pattern                                                                                    | Category     | Purpose                                     |
| ----------- | ---------- | ------------------------------------------------------------------------------------------ | ------------ | ------------------------------------------- |
| `Symbol`    | `Regex`    | `Microsoft.AspNetCore.Http.ConnectionInfo.(get_)?RemoteIpAddress/RemotePort`, `Features.IHttpConnectionFeature.(get_)?RemoteIpAddress` | `proxy-derived` | Client IP and port the ForwardedHeaders middleware rewrites from `X-Forwarded-For`; taint kinds `client-ip`, `http`. |
| `Symbol`    | `Regex`    | `HttpRequest.(get_)?Host`, `Http.Extensions.UriHelper.GetDisplayUrl/GetEncodedUrl`, `System.Web.HttpRequest.(get_)?Url` | `proxy-derived` | Request host and URLs built from it, rewritten from `X-Forwarded-Host`; taint kinds `host`, `http`. |
| `Symbol`    | `Regex`    | `HttpRequest.(get_)?(Scheme\|IsHttps)`                                                     | `proxy-derived` | Request scheme, rewritten from `X-Forwarded-Proto`; taint kinds `scheme`, `http`. |
| `Parameter` | `Exact`    | `Main`                                                                                     | `cli`        | Command-line `Main` arguments.              |
| `Parameter` | `Exact`    | `request`                                                                                  | `message`    | Request/message handler input.              |
| `Parameter` | `Exact`    | `command`                                                                                  | `message`    | Command handler input.                      |
| `Parameter` | `Exact`    | `query`                                                                                    | `message`    | Query handler input.                        |
| `Parameter` | `Exact`    | `model`                                                                                    | `http`       | MVC model-bound input.                      |
| `Parameter` | `Exact`    | `input`                                                                                    | `input`      | Generic input parameter.                    |
| `Attribute` | `Prefix`   | `HttpGet`, `HttpPost`, `HttpPut`, `HttpDelete`, `HttpPatch`                                | `http`       | ASP.NET endpoint parameters.                |
| `Attribute` | `Prefix`   | `Route`                                                                                    | `http`       | ASP.NET route endpoint parameter.           |
| `Attribute` | `Contains` | `FunctionName`, `HttpTrigger`                                                              | `serverless` | Azure Function entry points.                |
| `Type`      | `Contains` | `Microsoft.AspNetCore.Http.HttpRequest`, `Microsoft.AspNetCore.Http.HttpContext`           | `http`       | ASP.NET request/context objects.            |
| `Type`      | `Contains` | `Microsoft.AspNetCore.Http.IFormFile`                                                      | `http`       | Uploaded files.                             |
| `Method`    | `Contains` | `System.Console.ReadLine`                                                                  | `cli`        | Console input.                              |
| `Symbol`    | `Contains` | `.Request.Query`, `.Request.Form`, `.Request.Body`, `.Request.Headers`, `.Request.Cookies` | `http`       | ASP.NET request collections.                |
| `Symbol`    | `Regex`    | `System.Web.HttpRequest(Base)?.(get_)?(Form\|Cookies\|Params)`                             | `http`       | Classic ASP.NET form fields, cookies and parameters. |
| `Code`      | `Contains` | `Request[`, `Request.QueryString`                                                          | `http`       | Legacy ASP.NET request collection fallback. |
| `Method`    | `Regex`    | `System.Web.UI.WebControls.(TextBox\|ListControl\|DropDownList\|ListBox\|CheckBoxList\|RadioButtonList\|ListItem\|HiddenField\|ServerValidateEventArgs).(Text\|Value\|SelectedValue)` | `webforms` | ASP.NET WebForms input control values, the items of a list control and the value a `CustomValidator` hands its handler. |
| `Method`    | `Regex`    | `System.Web.UI.HtmlControls.(HtmlInputControl\|HtmlInputText\|HtmlInputFile\|HtmlTextArea\|HtmlSelect).(Text\|Value\|SelectedValue)` | `webforms` | ASP.NET WebForms input control values (`HtmlInputControl` declares the `Value` of an `HtmlInputHidden`; the buttons, the image and the check box that inherit it are not sources). |
| `Method`    | `Regex`    | `System.Windows.Forms.(TextBox\|TextBoxBase\|MaskedTextBox\|RichTextBox\|ComboBox\|ListBox\|CheckedListBox\|ListControl\|DateTimePicker\|NumericUpDown\|TrackBar\|UpDownBase\|DomainUpDown\|ToolStripControlHost).(Text\|Value\|SelectedValue)` | `webforms` | Windows Forms input control values (`ToolStripControlHost` declares the `Text` of a `ToolStripTextBox` and a `ToolStripComboBox`). |
| `Method`    | `Regex`    | `System.Windows.Controls.(TextBox\|ComboBox\|Slider\|DatePicker).(Text\|Value\|SelectedValue)`, `System.Windows.Controls.Primitives.(TextBoxBase\|Selector\|RangeBase).(Text\|Value\|SelectedValue)` | `webforms` | WPF input control values (`Selector.SelectedValue` and `RangeBase.Value` are declared under `Controls.Primitives`; a `ProgressBar` or `ScrollBar`, which inherit `RangeBase.Value`, is not a source). |
| `Code`      | `Regex`    | `(this.\|Me.)?(txt\|tbx?\|textbox\|ddl\|dropdown\|hdn\|hidden\|input)[A-Za-z0-9_]*.(Text\|Value\|SelectedValue)` | `webforms` | Unbound fallback (Confidence Low): a member read whose receiver is a field or binds nothing, in the direct walk and in method summaries alike; a field whose bound type is a framework container is not judged by name. |
| `Code`      | `Contains` | `.SelectedItem.Value`                                                                      | `webforms`   | ASP.NET WebForms selected value.            |
| `Type`      | `Contains` | `Grpc.Core.ServerCallContext`                                                              | `rpc`        | gRPC server call context.                   |

Beside these symbol patterns, a direct read of a forwarded header by literal name is a
`proxy-derived` source of taint kind `forwarded-header`: `Request.Headers["X-Forwarded-For"]`,
`Request.Headers.TryGetValue("X-Forwarded-For", ...)`, `Request.ServerVariables["HTTP_X_FORWARDED_FOR"]`,
legacy `Request.Headers.Get("X-Forwarded-Host")` and `[FromHeader(Name = "X-Forwarded-For")]`. The
matched receiver must be the request's header dictionary (`Response.Headers` gives nothing), the
name must be a string literal from the set `forwarded`, `x-forwarded-for`, `x-forwarded-host`,
`x-forwarded-proto`, `x-forwarded-port`, `x-real-ip`, `client-ip` (or one of the framework's own
`ForwardedHeadersDefaults.XForwardedForHeaderName`, `XForwardedHostHeaderName` and
`XForwardedProtoHeaderName`), and the lower-cased header name
is recorded in the source node's `Properties.header`. These reads are matched on the
resolved receiver member, never on code text, and work the same from assembly-only input.

### Always-on sinks

| Kind     | Match      | Pattern                                                                                                    | Category          | Purpose                                                                                             |
| -------- | ---------- | ---------------------------------------------------------------------------------------------------------- | ----------------- | --------------------------------------------------------------------------------------------------- |
| `Method` | `Contains` | `System.Diagnostics.Process.Start`                                                                         | `command`         | Process execution.                                                                                  |
| `Type`   | `Contains` | `System.Diagnostics.ProcessStartInfo`                                                                      | `command`         | Process execution configuration.                                                                    |
| `Method` | `Contains` | `System.Diagnostics.Process.Run`                                                                           | `command`         | .NET 11 run-and-capture helpers (`Run`, `RunAsync`, `RunAndCaptureText`, `RunAndCaptureTextAsync`). |
| `Method` | `Contains` | `System.Diagnostics.Process.StartAndForget`                                                                | `command`         | .NET 11 fire-and-forget process launch.                                                             |
| `Method` | `Contains` | `Microsoft.Win32.SafeHandles.SafeProcessHandle.Start`                                                      | `command`         | .NET 11 process launch via safe handle.                                                             |
| `Method` | `Contains` | `System.IO.File.`, `System.IO.Directory.`, `System.IO.FileStream`, `System.IO.Path.Combine`                | `file`            | File and path operations.                                                                           |
| `Method` | `Contains` | `System.IO.Stream.CopyTo`, `System.IO.MemoryStream.WriteTo`, `System.IO.FileInfo.CopyTo`, `Microsoft.AspNetCore.Http.IFormFile.CopyTo`       | `file`            | Stream, file and upload copies, sync and async. `Stream.CopyTo` judges its receiver and destination, `MemoryStream.WriteTo` its receiver and stream, `IFormFile.CopyTo` its receiver and target, `FileInfo.CopyTo` its destination file name alone; a copy whose destination is statically a `MemoryStream` writes no file and is not a sink, but the stream holds the value from then on, so a later write of it is.             |
| `Name`   | `Exact`    | `SaveAs`, `CopyTo` (unresolved calls only)                                                                 | `file`            | Upload/file copy helpers.                                                                           |
| `Code`   | `Contains` | `SaveAs(`, `CopyTo(` (unresolved calls only), `Server.MapPath`                                             | `file`            | Legacy file operation fallback.                                                                     |
| `Method` | `Contains` | `System.Net.Http.HttpClient.`                                                                              | `network`         | Outbound HTTP request.                                                                              |
| `Method` | `Contains` | `System.Net.Http.Json.HttpClientJsonExtensions.`                                                           | `network`         | Outbound HTTP JSON request (`requestUri` argument only).                                            |
| `Method` | `Regex`    | `HttpRequestMessage` constructor and `RequestUri` setter                                                   | `network`         | Outbound request target (`requestUri`/`value` argument only).                                       |
| `Method` | `Regex`    | `WebRequest.Create*`, `HttpWebRequest.Create*`                                                             | `network`         | Outbound WebRequest.                                                                                |
| `Method` | `Regex`    | `WebClient.Download*`/`Upload*`/`Open*`                                                                    | `network`         | Outbound WebClient request (`address` argument only).                                               |
| `Method` | `Contains` | `Response.Redirect`                                                                                        | `redirect`        | HTTP redirect.                                                                                      |
| `Name`   | `Exact`    | `Redirect`                                                                                                 | `redirect`        | HTTP redirect helper.                                                                               |
| `Method` | `Contains` | `GetGrain`                                                                                                 | `rpc`             | Orleans grain dispatch.                                                                             |
| `Name`   | `Exact`    | `GetGrain`                                                                                                 | `rpc`             | Orleans grain dispatch by simple name.                                                              |
| `Method` | `Contains` | `System.Data.SqlClient.SqlCommand`, `Microsoft.Data.SqlClient.SqlCommand`, `MySqlCommand`, `SqliteCommand` | `sql`             | SQL command construction/execution.                                                                 |
| `Name`   | `Exact`    | `ExecuteNonQuery`, `ExecuteReader`                                                                         | `sql`             | SQL command execution.                                                                              |
| `Method` | `Contains` | `ExecuteSqlRaw`, `FromSqlRaw`, `SqlQueryRaw`                                                               | `sql`             | Entity Framework raw SQL (`sql` argument only; the parameter values are bound).                     |
| `Method` | `Contains` | `System.Data.Common.DbDataSource.CreateCommand`                                                            | `sql`             | ADO.NET data-source command text.                                                                   |
| `Method` | `Regex`    | `DbCommand`/`IDbCommand`/`DbBatchCommand` `set_CommandText`                                                | `sql`             | `cmd.CommandText = q` on the provider-neutral command types.                                        |
| `Method` | `Contains` | `System.Reflection.Assembly.Load`, `System.Type.GetType`                                                   | `reflection`      | Dynamic loading/type lookup.                                                                        |
| `Method` | `Contains` | `System.Activator.CreateInstance`, `System.Runtime.Loader.AssemblyLoadContext.LoadFrom`                    | `reflection`      | Dynamic instantiation and assembly loading.                                                         |
| `Method` | `Regex`    | `System.Reflection.Assembly.GetType(string…)`                                                              | `reflection`      | Type lookup by name in an assembly.                                                                 |
| `Method` | `Contains` | `BinaryFormatter.Deserialize`                                                                              | `deserialization` | BinaryFormatter deserialization.                                                                    |
| `Name`   | `Exact`    | `Deserialize`                                                                                              | `deserialization` | Generic object deserialization.                                                                     |

### Always-on passthroughs

These calls preserve taint through common string transformations:

| Kind     | Match      | Pattern                | Category |
| -------- | ---------- | ---------------------- | -------- |
| `Method` | `Contains` | `System.String.Concat` | `string` |
| `Method` | `Contains` | `System.String.Format` | `string` |
| `Method` | `Contains` | `ToString`             | `string` |
| `Method` | `Contains` | `Trim`                 | `string` |
| `Method` | `Contains` | `Replace`              | `string` |

### Always-on sanitizers and validators

| Kind     | Match      | Pattern                                                                 | Category          | Purpose                                                                                                             |
| -------- | ---------- | ----------------------------------------------------------------------- | ----------------- | ------------------------------------------------------------------------------------------------------------------- |
| `Method` | `Contains` | `System.Text.Encodings.Web.TextEncoder.Encode`, `HtmlEncoder.Encode`    | `html-encoding`   | Web text encoding (`HtmlEncoder.Default.Encode` binds to `TextEncoder.Encode`); neutralizes `xss`, `header`, `log`. |
| `Method` | `Contains` | `System.Net.WebUtility.HtmlEncode`, `System.Web.HttpUtility.HtmlEncode` | `html-encoding`   | HTML encoding; neutralizes `xss`.                                                                                   |
| `Method` | `Contains` | `System.Uri.EscapeDataString`                                           | `url-encoding`    | URL component encoding; neutralizes `xss`, `header`, `log`, `redirect`.                                             |
| `Method` | `Regex`    | numeric/date/`Guid` `Parse`/`ParseExact`, `Convert.To<numeric>`         | `type-conversion` | A parsed value carries no injectable text.                                                                          |
| `Method` | `Contains` | `System.Text.RegularExpressions.Regex.Escape`                           | `regex-escaping`  | Neutralizes `redos`.                                                                                                |
| `Method` | `Contains` | `System.Text.RegularExpressions.Regex.IsMatch`                          | `validation`      | Regex validator used as a guard.                                                                                    |
| `Name`   | `Exact`    | `IsMatch`                                                               | `validation`      | Validator method by simple name.                                                                                    |
| `Name`   | `Exact`    | `TryParse`                                                              | `validation`      | Parse validator.                                                                                                    |

Validator/sanitizer matches can stop taint for the matched expression. An encoder neutralizes only the sink categories listed (`sanitizesCategories`): an HTML-encoded value still reaches a command or file sink. A validator's `out` value (`int.TryParse(q, out var n)`) is clean, and an early exit (`if (!IsMatch(q)) return;`) validates `q` for the code behind it. Validator guards can suppress taint on validated branches and keep taint on unvalidated branches for positive and negated conditions, comparisons with `true` or `false`, `&&` and `||`.

## Optional packs

### `aspnet`

Adds ASP.NET MVC binding and redirect patterns.

| Target    | Kind        | Match      | Pattern                                                                                                     | Category              | Purpose                                                                                                                                                     |
| --------- | ----------- | ---------- | ----------------------------------------------------------------------------------------------------------- | --------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Source    | `Type`      | `Contains` | `Microsoft.AspNetCore.Mvc.IActionResult`                                                                    | `http`                | MVC action result context.                                                                                                                                  |
| Source    | `Attribute` | `Contains` | `FromBody`                                                                                                  | `http`                | Model-bound body input.                                                                                                                                     |
| Source    | `Attribute` | `Contains` | `FromQuery`                                                                                                 | `http`                | Query input.                                                                                                                                                |
| Source    | `Attribute` | `Contains` | `FromForm`                                                                                                  | `http`                | Form input.                                                                                                                                                 |
| Source    | `Attribute` | `Contains` | `FromRoute`                                                                                                 | `http`                | Route input.                                                                                                                                                |
| Source    | `Attribute` | `Contains` | `FromHeader`                                                                                                | `http`                | Header input.                                                                                                                                               |
| Source    | `Attribute` | `Contains` | `AsParameters`                                                                                              | `http`                | Minimal-API `[AsParameters]` bound input.                                                                                                                   |
| Source    | `Attribute` | `Contains` | `BindProperty`                                                                                              | `http`                | Razor Pages request-bound property (also every settable property of a `[BindProperties]` type).                                                             |
| Source    | `Attribute` | `Contains` | `SupplyParameterFromQuery`                                                                                  | `http`                | Blazor query-string bound property.                                                                                                                         |
| Source    | `Attribute` | `Contains` | `SupplyParameterFromForm`                                                                                   | `http`                | Blazor form bound property.                                                                                                                                 |
| Sink      | `Method`    | `Regex`    | `ControllerBase.Redirect`, `RedirectPermanent`, `RedirectPreserveMethod`, `RedirectPermanentPreserveMethod` | `redirect`            | ASP.NET redirect to a URL. `LocalRedirect` (rejects non-local URLs) and `RedirectToAction`/`RedirectToPage`/`RedirectToRoute` (route values) are not sinks. |
| Sink      | `Method`    | `Contains` | `Microsoft.AspNetCore.Mvc.RedirectResult..ctor`                                                             | `redirect`            | Redirect result (`url` argument only).                                                                                                                      |
| Sink      | `Method`    | `Contains` | `Microsoft.AspNetCore.Mvc.ControllerBase.PhysicalFile`                                                      | `file`                | Physical file result (`physicalPath` argument only).                                                                                                        |
| Sink      | `Method`    | `Regex`    | `Results`/`TypedResults` `File`, `PhysicalFile`                                                             | `file`                | Minimal API file result (`path` argument only).                                                                                                             |
| Sanitizer | `Name`      | `Exact`    | `IsLocalUrl`                                                                                                | `redirect-validation` | Local-URL check guarding a redirect.                                                                                                                        |

### `data`

Adds data-access sinks and SQL parameterization sanitizers.

| Target    | Kind     | Match      | Pattern                    | Category               | Purpose                                                   |
| --------- | -------- | ---------- | -------------------------- | ---------------------- | --------------------------------------------------------- |
| Sink      | `Method` | `Contains` | `Dapper.SqlMapper.Query`   | `sql`                  | Dapper raw SQL query (`sql`/`command` argument only).     |
| Sink      | `Method` | `Contains` | `Dapper.SqlMapper.Execute` | `sql`                  | Dapper raw SQL execution (`sql`/`command` argument only). |
| Sink      | `Method` | `Contains` | `Npgsql.NpgsqlCommand`     | `sql`                  | PostgreSQL command.                                       |
| Sanitizer | `Name`   | `Exact`    | `AddWithValue`             | `sql-parameterization` | Parameterized SQL binding.                                |
| Sanitizer | `Name`   | `Exact`    | `Add`                      | `sql-parameterization` | Parameterized SQL binding.                                |

### `filesystem`

Adds file-system sinks, the archive-entry source and the path sanitizer. `Path.GetFullPath` is not a sanitizer: it resolves `..` segments without confining the result to a base directory.

| Target    | Kind     | Match      | Pattern                                                                                                                        | Category          | Purpose                                                |
| --------- | -------- | ---------- | ------------------------------------------------------------------------------------------------------------------------------ | ----------------- | ------------------------------------------------------ |
| Source    | `Symbol` | `Regex`    | `ZipArchiveEntry.FullName`/`Name`, `TarEntry.Name`/`LinkName`                                                                  | `archive`         | Archive entry name (zip slip).                         |
| Sink      | `Method` | `Regex`    | `FileInfo`/`DirectoryInfo` constructors                                                                                        | `file`            | File system info construction.                         |
| Sink      | `Method` | `Regex`    | `StreamReader`/`StreamWriter` constructors                                                                                     | `file`            | Reader/writer opened by path (`path` argument only).   |
| Sink      | `Method` | `Regex`    | `ZipFile`/`ZipFileExtensions` `ExtractToFile*`/`ExtractToDirectory*`, `TarFile.ExtractToDirectory*`, `TarEntry.ExtractToFile*` | `file`            | Archive extraction target (destination argument only). |
| Sanitizer | `Method` | `Contains` | `System.IO.Path.GetFileName`                                                                                                   | `path-validation` | Limits path traversal to filename extraction.          |

### `serialization`

Adds deserialization sinks.

| Target | Kind     | Match      | Pattern                                              | Category          | Purpose               |
| ------ | -------- | ---------- | ---------------------------------------------------- | ----------------- | --------------------- |
| Sink   | `Method` | `Contains` | `Newtonsoft.Json.JsonConvert.DeserializeObject`      | `deserialization` | JSON deserialization. |
| Sink   | `Method` | `Contains` | `System.Text.Json.JsonSerializer.Deserialize`        | `deserialization` | JSON deserialization. |
| Sink   | `Method` | `Contains` | `YamlDotNet.Serialization.IDeserializer.Deserialize` | `deserialization` | YAML deserialization. |

### `cloud`

Adds serverless trigger sources.

| Target | Kind        | Match      | Pattern             | Category     | Purpose                    |
| ------ | ----------- | ---------- | ------------------- | ------------ | -------------------------- |
| Source | `Attribute` | `Contains` | `QueueTrigger`      | `serverless` | Azure Queue trigger.       |
| Source | `Attribute` | `Contains` | `ServiceBusTrigger` | `serverless` | Azure Service Bus trigger. |
| Source | `Attribute` | `Contains` | `KafkaTrigger`      | `serverless` | Kafka trigger.             |

### `rpc`

Adds namespace-based RPC request sources.

| Target | Kind        | Match    | Pattern   | Category | Purpose                |
| ------ | ----------- | -------- | --------- | -------- | ---------------------- |
| Source | `Namespace` | `Prefix` | `Orleans` | `rpc`    | Orleans grain request. |
| Source | `Namespace` | `Prefix` | `Grpc`    | `rpc`    | gRPC request.          |

### `auth`

Adds authentication and token-generation sinks.

| Target | Kind   | Match   | Pattern                           | Category | Purpose                          |
| ------ | ------ | ------- | --------------------------------- | -------- | -------------------------------- |
| Sink   | `Name` | `Exact` | `CreateToken`                     | `auth`   | Token creation.                  |
| Sink   | `Name` | `Exact` | `SignInAsync`                     | `auth`   | Authentication sign-in.          |
| Sink   | `Name` | `Exact` | `GeneratePasswordResetTokenAsync` | `auth`   | Password reset token generation. |

### `crypto`

Adds source-to-crypto data-flow patterns. For a deeper crypto inventory, use the separate `crypto` command; this pack is specifically for data-flow slicing.

| Target    | Kind     | Match      | Pattern                                              | Category          | Taint kinds                        | Purpose                                 |
| --------- | -------- | ---------- | ---------------------------------------------------- | ----------------- | ---------------------------------- | --------------------------------------- |
| Source    | `Code`   | `Contains` | `-----BEGIN`                                         | `crypto-material` | `secret`, `crypto-key`             | PEM-encoded crypto material.            |
| Source    | `Name`   | `Contains` | `key`                                                | `crypto-material` | `secret`, `crypto-key`             | Key-like values.                        |
| Source    | `Name`   | `Contains` | `secret`                                             | `secret`          | `secret`                           | Secret-like values.                     |
| Sink      | `Method` | `Contains` | `System.Security.Cryptography`                       | `crypto`          | `crypto-key`, `secret`             | Cryptographic API use.                  |
| Sink      | `Method` | `Contains` | `Microsoft.IdentityModel.Tokens`                     | `jwt`             | `jwt`, `secret`                    | JWT signing/validation API.             |
| Sink      | `Method` | `Contains` | `X509Certificate2`                                   | `certificate`     | `certificate`, `secret`            | Certificate loading.                    |
| Sink      | `Code`   | `Contains` | `ServerCertificateCustomValidationCallback`          | `tls`             | `certificate`                      | TLS certificate validation callback.    |
| Sanitizer | `Method` | `Contains` | `System.Security.Cryptography.RandomNumberGenerator` | `secure-random`   | removes `insecure-random` metadata | Cryptographically secure random source. |

## Choosing packs

Use `all` for broad security triage. Narrow packs when you want fewer categories or faster exploratory runs:

```bash
# Web/data review
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./src \
  --pattern-packs aspnet,data,filesystem \
  --o /tmp/web-dataflows.json

# Message/RPC review
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./src \
  --pattern-packs cloud,rpc,serialization \
  --o /tmp/message-dataflows.json

# Crypto-sensitive data-flow review
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./src \
  --pattern-packs crypto \
  --o /tmp/crypto-dataflows.json
```

Run with `--print-sources-sinks` to see which built-in and custom patterns matched in a project:

```bash
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./src \
  --pattern-packs all \
  --print-sources-sinks \
  --o /tmp/dosai-dataflows.json
```

## New packs (schema 4.0.0)

| Pack        | Sources                                                                                    | Sinks                                                                                                                                                                                                              |
| ----------- | ------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `grpc`      | `Grpc.Core.ServerCallContext` (rpc)                                                        | `GrpcChannel.ForAddress`, `Grpc.Net.Client.GrpcChannel` (network)                                                                                                                                                  |
| `messaging` | `ConsumeContext` (rpc)                                                                     | `IPublishEndpoint.Publish`, `ISendEndpoint.Send`, `DaprClient.InvokeMethodAsync` (messaging)                                                                                                                       |
| `ai`        | LLM model output (`ChatResponse`, `GetResponseAsync`, model output is attacker-influenced) | `IChatClient.GetResponseAsync`, `Kernel.InvokePromptAsync`, `ChatMessage` construction (exact type match, `ChatMessageDto` and other user DTOs are not prompts), `ChatClient.CompleteChatAsync` (prompt; CWE-1427) |
| `mcp`       | `[McpServerTool]`/`[McpServerPrompt]` parameters (mcp)                                     | `McpClientFactory.CreateAsync` (mcp-egress)                                                                                                                                                                        |

The `ai` pack is the prompt-injection rule set: untrusted input flowing into a chat message or
prompt invocation yields `PromptInjectionCandidate` weaknesses (CWE-1427); MCP tool arguments
yield `McpToolInjectionCandidate`. See [Framework semantics](./frameworks.md) for the provider
side (taint seeding of framework entry points).

## New packs (schema 4.1.0)

Six additional weakness-class packs ship enabled by default. Slices from these packs carry
severity (`Severity` on `DataFlowSlice` and `WeaknessCandidate`), and every mapped category
produces a CWE-stamped `WeaknessCandidate` kind (see [security analysis](./security-analysis.md)).

| Pack        | Sinks (category → weakness, CWE)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 | Paired mitigations                                                                                                                                                                                                                                                                                                                   |
| ----------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `xss`       | `IHtmlHelper.Raw`/`HtmlHelper.Raw`, legacy `HttpResponse.Write`/`WriteLiteral`, Blazor `MarkupString` construction or cast, `HtmlString` construction, `AppendHtml`/`AppendHtmlLine`, `.cshtml` `Html.Raw(`/`.InnerHtml =` code fallbacks (xss → XssCandidate, CWE-79)                                                                                                                                                                                                                                           | `TextEncoder.Encode` (`HtmlEncoder.Default.Encode`) / `WebUtility.HtmlEncode` (always-on sanitizers, scoped to `xss` and the other categories they neutralize); suppressed flows appear in `SanitizedFlows`                                                                                                                          |
| `xxe`       | `XmlDocument.Load*`, `XmlTextReader`, `XmlReader.Create`, `XDocument.Load`, `XPathDocument` (xxe → XxeCandidate, CWE-611)                                                                                                                                                                                                                                                                                                                                                                                        | Hardening markers, inline or prepared in an earlier statement: `XmlResolver = null`, `DtdProcessing.Prohibit`/`Ignore`, `XmlSecureResolver`. Source mode only: IL analysis sees the parse call but not the hardening, so IL-mode `xxe` slices are reported at `Low` confidence (severity demoted one rank) and say so in the summary |
| `injection` | LDAP: `DirectoryEntry`, `DirectorySearcher`, `SearchRequest`, `Novell.Directory.Ldap` (CWE-90); XPath: `SelectNodes`/`SelectSingleNode`, `XPathNavigator.*`, `XPathExpression.Compile` (CWE-643); NoSQL: `BsonDocument.Parse`, `FilterDefinitionBuilder.Where`, `RunCommand`, Redis `ScriptEvaluate`/`LuaScript` (CWE-943); code evaluation: Roslyn `CSharpScript` (`code` argument), Dynamic LINQ `DynamicQueryableExtensions` (expression-string arguments only) and `DynamicExpressionParser.Parse*` (CWE-94) | none                                                                                                                                                                                                                                                                                                                                 |
| `log`       | `ILogger`/`Serilog`/`NLog`/`log4net`/`Console` message bodies (log → CWE-117, Low severity); `IHeaderDictionary.Append/Add`, `AppendHeader` response headers (header → CWE-113)                                                                                                                                                                                                                                                                                                                                  | `UrlEncoder.Encode`/`WebUtility.UrlEncode`, newline-strip `Replace` calls (crlf-strip)                                                                                                                                                                                                                                               |
| `redos`     | `new Regex(tainted)` and static `Regex.IsMatch`/`Match`/`Matches`/`Replace`/`Split`/`Count`/`EnumerateMatches`/`EnumerateSplits` with a tainted `pattern` argument (Medium; a tainted input matched against a fixed pattern is validation, not a finding) (CWE-1333); catastrophically-backtracking `new Regex("literal")` patterns are additionally flagged statically in `Diagnostics`                                                                                                                         | none                                                                                                                                                                                                                                                                                                                                 |
| `template`  | Fluid, Scriban, Handlebars.NET, RazorEngine, DotLiquid parse/render of tainted template source (CWE-1336)                                                                                                                                                                                                                                                                                                                                                                                                        | none                                                                                                                                                                                                                                                                                                                                 |

### Hygiene fixes in 4.1.0

- The `data` pack's bare `Add` sanitizer is gone: only provider parameter collections
  (`SqlParameterCollection.Add`, `NpgsqlParameterCollection.Add`, `NpgsqlParameter`/`SqlParameter`
  construction) sanitize. `List<T>.Add` no longer masks SQL flows, and storing a tainted value
  into a collection now taints the collection so read-backs still reach sinks.
- The crypto `key`/`secret` sources require compound identifiers: bare `key`/`keys` names (every
  `KeyValuePair` iteration, every cache dictionary) mint nothing, and `Monkey`/`secretaryNote`
  never matched. `apiKey`, `client_secret`, `session_key`, and `hmacKey` still do.
- The IL-mode short-pattern noise filter (bare `Name`/`Contains` patterns under four characters)
  now applies in source mode too, so both modes agree.

## Severity (schema 4.1.0)

Every slice and weakness candidate carries `Severity` (`info|low|medium|high`), defaulting by sink
category: injection primitives (command/sql/file/xss/xxe/ldap/xpath/nosql/template/crypto family)
are `high`; exposure classes (redirect/header/prompt/rpc) are `medium`; log/redos are `low`.
Pattern authors can override the default with a sink pattern's optional `Severity` field. A slice
carries the lower of its source's and its sink's pattern confidence (issue #167), and a `Low`
confidence is demoted one severity rank, so heuristic fallbacks (Razor `Html.Raw(` code text, the
WebForms control-name source, logger extension heuristics) never trip a
`NewHighSeveritySlices` CI gate on their own, whichever end of the flow they matched.
The `diff` command is severity-aware and reports a `RiskDelta` including `NewHighSeveritySlices`.
