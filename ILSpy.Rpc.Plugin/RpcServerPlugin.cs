// Copyright (c) 2024 ILSpy Contributors
// This code is distributed under MIT X11 license (for details please see \doc\license.txt)

using System;
using System.Collections.Generic;
using System.Composition;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.Output;
using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.ILSpy;
using ICSharpCode.ILSpy.AssemblyTree;
using ICSharpCode.ILSpy.TreeNodes;
using ICSharpCode.ILSpy.Util;
using ICSharpCode.ILSpyX;
using ICSharpCode.ILSpyX.TreeView;

namespace ILSpy.Rpc.Plugin
{
	/// <summary>
	/// ILSpy RPC Server Plugin - Provides HTTP API for external tools to interact with ILSpy
	/// </summary>
	[Export(typeof(IAboutPageAddition))]
	[Shared]
	public class RpcServerPlugin : IAboutPageAddition
	{
		private readonly AssemblyTreeModel assemblyTreeModel;
		private readonly LanguageService languageService;
		private readonly SettingsService settingsService;
		private HttpListener httpListener;
		private CancellationTokenSource cancellationTokenSource;
		private Task listenerTask;
		private const int DefaultPort = 9001;
		private const string Prefix = "http://localhost:9001/";

		private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			WriteIndented = true,
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
		};

		[ImportingConstructor]
		public RpcServerPlugin(AssemblyTreeModel assemblyTreeModel, LanguageService languageService, SettingsService settingsService)
		{
			this.assemblyTreeModel = assemblyTreeModel;
			this.languageService = languageService;
			this.settingsService = settingsService;

			// Start the HTTP server when the plugin is loaded
			StartServer();
		}

		public void Write(ISmartTextOutput textOutput)
		{
			textOutput.WriteLine();
			textOutput.Write("RPC Server Plugin: ");
			if (httpListener?.IsListening == true)
			{
				textOutput.Write($"Running on {Prefix}");
			}
			else
			{
				textOutput.Write("Not running");
			}
			textOutput.WriteLine();
		}

		private void StartServer()
		{
			try
			{
				httpListener = new HttpListener();
				httpListener.Prefixes.Add(Prefix);
				httpListener.Start();

				cancellationTokenSource = new CancellationTokenSource();
				listenerTask = Task.Run(() => ListenAsync(cancellationTokenSource.Token));

				System.Diagnostics.Debug.WriteLine($"RPC Server started on {Prefix}");
			}
			catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine($"Failed to start RPC Server: {ex.Message}");
			}
		}

		private async Task ListenAsync(CancellationToken cancellationToken)
		{
			while (!cancellationToken.IsCancellationRequested && httpListener.IsListening)
			{
				try
				{
					var context = await httpListener.GetContextAsync().ConfigureAwait(false);
					_ = Task.Run(() => HandleRequestAsync(context), cancellationToken);
				}
				catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
				{
					break;
				}
				catch (ObjectDisposedException)
				{
					break;
				}
				catch (Exception ex)
				{
					System.Diagnostics.Debug.WriteLine($"RPC Server error: {ex.Message}");
				}
			}
		}

		private async Task HandleRequestAsync(HttpListenerContext context)
		{
			var request = context.Request;
			var response = context.Response;

			// Enable CORS
			response.Headers.Add("Access-Control-Allow-Origin", "*");
			response.Headers.Add("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
			response.Headers.Add("Access-Control-Allow-Headers", "Content-Type");

			if (request.HttpMethod == "OPTIONS")
			{
				response.StatusCode = 200;
				response.Close();
				return;
			}

			try
			{
				var path = request.Url?.AbsolutePath ?? "";
				object result;

				switch (path)
				{
					case "/api/status":
						result = await HandleStatus();
						break;
					case "/api/assemblies":
						result = await HandleAssemblies();
						break;
					case "/api/selected":
						result = await HandleSelected();
						break;
					case "/api/decompile/type":
						result = await HandleDecompileType(request);
						break;
					case "/api/decompile/method":
						result = await HandleDecompileMethod(request);
						break;
					case "/api/types":
						result = await HandleTypes(request);
						break;
					case "/api/search":
						result = await HandleSearch(request);
						break;
					default:
						response.StatusCode = 404;
						result = new ErrorResponse { Error = "Endpoint not found", Path = path };
						break;
				}

				await WriteJsonResponse(response, result);
			}
			catch (Exception ex)
			{
				response.StatusCode = 500;
				await WriteJsonResponse(response, new ErrorResponse { Error = ex.Message });
			}
		}

		private async Task WriteJsonResponse(HttpListenerResponse response, object data)
		{
			response.ContentType = "application/json; charset=utf-8";
			var json = JsonSerializer.Serialize(data, JsonOptions);
			var buffer = Encoding.UTF8.GetBytes(json);
			response.ContentLength64 = buffer.Length;
			await response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
			response.Close();
		}

		private async Task<string> ReadRequestBody(HttpListenerRequest request)
		{
			using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
			return await reader.ReadToEndAsync();
		}

		#region API Handlers

		private Task<StatusResponse> HandleStatus()
		{
			return Task.FromResult(new StatusResponse
			{
				Status = "running",
				IlspyVersion = DecompilerVersionInfo.FullVersion,
				Port = DefaultPort
			});
		}

		private Task<AssembliesResponse> HandleAssemblies()
		{
			return Application.Current.Dispatcher.InvokeAsync(() =>
			{
				var assemblies = assemblyTreeModel.AssemblyList.GetAssemblies()
					.Select(a => new AssemblyInfo
					{
						FileName = a.FileName,
						ShortName = a.ShortName,
						IsLoaded = a.IsLoaded,
						HasLoadError = a.HasLoadError
					})
					.ToList();

				return new AssembliesResponse { Assemblies = assemblies };
			}).Task;
		}

		private Task<SelectedNodeResponse> HandleSelected()
		{
			return Application.Current.Dispatcher.InvokeAsync(() =>
			{
				var selectedItem = assemblyTreeModel.SelectedItem;
				if (selectedItem == null)
				{
					return new SelectedNodeResponse { HasSelection = false };
				}

				var result = new SelectedNodeResponse
				{
					HasSelection = true,
					NodeType = selectedItem.GetType().Name,
					Text = selectedItem.Text?.ToString()
				};

				switch (selectedItem)
				{
					case AssemblyTreeNode atn:
						result.AssemblyPath = atn.LoadedAssembly.FileName;
						break;
					case TypeTreeNode ttn:
						result.TypeName = ttn.TypeDefinition.FullName;
						result.AssemblyPath = GetAssemblyPath(ttn);
						break;
					case MethodTreeNode mtn:
						result.TypeName = mtn.MethodDefinition.DeclaringType?.FullName;
						result.MemberName = mtn.MethodDefinition.Name;
						result.AssemblyPath = GetAssemblyPath(mtn);
						break;
					case FieldTreeNode ftn:
						result.TypeName = ftn.FieldDefinition.DeclaringType?.FullName;
						result.MemberName = ftn.FieldDefinition.Name;
						result.AssemblyPath = GetAssemblyPath(ftn);
						break;
					case PropertyTreeNode ptn:
						result.TypeName = ptn.PropertyDefinition.DeclaringType?.FullName;
						result.MemberName = ptn.PropertyDefinition.Name;
						result.AssemblyPath = GetAssemblyPath(ptn);
						break;
					case EventTreeNode etn:
						result.TypeName = etn.EventDefinition.DeclaringType?.FullName;
						result.MemberName = etn.EventDefinition.Name;
						result.AssemblyPath = GetAssemblyPath(etn);
						break;
					case NamespaceTreeNode ntn:
						result.Namespace = ntn.Name;
						break;
				}

				return result;
			}).Task;
		}

		private string GetAssemblyPath(SharpTreeNode node)
		{
			var current = node;
			while (current != null)
			{
				if (current is AssemblyTreeNode atn)
					return atn.LoadedAssembly.FileName;
				current = current.Parent;
			}
			return null;
		}

		private async Task<DecompileResponse> HandleDecompileType(HttpListenerRequest request)
		{
			var body = await ReadRequestBody(request);
			var req = JsonSerializer.Deserialize<DecompileTypeRequest>(body, JsonOptions);

			if (string.IsNullOrEmpty(req?.TypeName))
			{
				return new DecompileResponse { Error = "typeName is required" };
			}

			return await Application.Current.Dispatcher.InvokeAsync(() =>
			{
				var typeDefinition = FindType(req.TypeName, req.AssemblyName);
				if (typeDefinition == null)
				{
					return new DecompileResponse { Error = $"Type '{req.TypeName}' not found" };
				}

				var output = new StringWriter();
				var textOutput = new PlainTextOutput(output);
				var language = languageService.Language;
				var options = new DecompilationOptions(
					languageService.LanguageVersion,
					settingsService.DecompilerSettings,
					settingsService.DisplaySettings);

				language.DecompileType(typeDefinition, textOutput, options);

				return new DecompileResponse
				{
					Code = output.ToString(),
					TypeName = typeDefinition.FullName,
					Language = language.Name
				};
			});
		}

		private async Task<DecompileResponse> HandleDecompileMethod(HttpListenerRequest request)
		{
			var body = await ReadRequestBody(request);
			var req = JsonSerializer.Deserialize<DecompileMethodRequest>(body, JsonOptions);

			if (string.IsNullOrEmpty(req?.TypeName) || string.IsNullOrEmpty(req?.MethodName))
			{
				return new DecompileResponse { Error = "typeName and methodName are required" };
			}

			return await Application.Current.Dispatcher.InvokeAsync(() =>
			{
				var typeDefinition = FindType(req.TypeName, req.AssemblyName);
				if (typeDefinition == null)
				{
					return new DecompileResponse { Error = $"Type '{req.TypeName}' not found" };
				}

				var methods = typeDefinition.Methods.Where(m => m.Name == req.MethodName).ToList();
				if (methods.Count == 0)
				{
					return new DecompileResponse { Error = $"Method '{req.MethodName}' not found in type '{req.TypeName}'" };
				}

				var output = new StringWriter();
				var textOutput = new PlainTextOutput(output);
				var language = languageService.Language;
				var options = new DecompilationOptions(
					languageService.LanguageVersion,
					settingsService.DecompilerSettings,
					settingsService.DisplaySettings);

				foreach (var method in methods)
				{
					language.DecompileMethod(method, textOutput, options);
					output.WriteLine();
				}

				return new DecompileResponse
				{
					Code = output.ToString(),
					TypeName = typeDefinition.FullName,
					MemberName = req.MethodName,
					Language = language.Name
				};
			});
		}

		private async Task<TypesResponse> HandleTypes(HttpListenerRequest request)
		{
			string assemblyName = null;

			if (request.HttpMethod == "POST")
			{
				var body = await ReadRequestBody(request);
				if (!string.IsNullOrEmpty(body))
				{
					var req = JsonSerializer.Deserialize<TypesRequest>(body, JsonOptions);
					assemblyName = req?.AssemblyName;
				}
			}

			return await Application.Current.Dispatcher.InvokeAsync(() =>
			{
				LoadedAssembly targetAssembly = null;

				if (!string.IsNullOrEmpty(assemblyName))
				{
					targetAssembly = assemblyTreeModel.AssemblyList.GetAssemblies()
						.FirstOrDefault(a => a.ShortName.Equals(assemblyName, StringComparison.OrdinalIgnoreCase)
							|| a.FileName.Equals(assemblyName, StringComparison.OrdinalIgnoreCase));
				}
				else
				{
					// Try to get from selected node
					var selected = assemblyTreeModel.SelectedItem;
					while (selected != null)
					{
						if (selected is AssemblyTreeNode atn)
						{
							targetAssembly = atn.LoadedAssembly;
							break;
						}
						selected = selected.Parent;
					}

					// Fall back to first loaded assembly
					if (targetAssembly == null)
					{
						targetAssembly = assemblyTreeModel.AssemblyList.GetAssemblies().FirstOrDefault();
					}
				}

				if (targetAssembly == null)
				{
					return new TypesResponse { Error = "No assembly found", Types = new List<TypeInfo>() };
				}

				var typeSystem = targetAssembly.GetTypeSystemOrNull();
				if (typeSystem == null)
				{
					return new TypesResponse { Error = "Could not load type system", Types = new List<TypeInfo>() };
				}

				var types = typeSystem.MainModule.TopLevelTypeDefinitions
					.Select(t => new TypeInfo
					{
						FullName = t.FullName,
						Name = t.Name,
						Namespace = t.Namespace,
						Kind = t.Kind.ToString(),
						IsPublic = t.Accessibility == ICSharpCode.Decompiler.TypeSystem.Accessibility.Public
					})
					.OrderBy(t => t.FullName)
					.ToList();

				return new TypesResponse
				{
					AssemblyName = targetAssembly.ShortName,
					Types = types
				};
			});
		}

		private async Task<SearchResponse> HandleSearch(HttpListenerRequest request)
		{
			var body = await ReadRequestBody(request);
			var req = JsonSerializer.Deserialize<SearchRequest>(body, JsonOptions);

			if (string.IsNullOrEmpty(req?.Query))
			{
				return new SearchResponse { Error = "query is required", Results = new List<SearchResult>() };
			}

			return await Application.Current.Dispatcher.InvokeAsync(() =>
			{
				var results = new List<SearchResult>();
				var query = req.Query.ToLowerInvariant();
				var kind = req.Kind?.ToLowerInvariant() ?? "all";

				foreach (var assembly in assemblyTreeModel.AssemblyList.GetAssemblies())
				{
					var typeSystem = assembly.GetTypeSystemOrNull();
					if (typeSystem == null)
						continue;

					foreach (var type in typeSystem.MainModule.TopLevelTypeDefinitions)
					{
						SearchInType(type, query, kind, assembly.ShortName, results);
					}
				}

				return new SearchResponse
				{
					Query = req.Query,
					Kind = kind,
					Results = results.Take(100).ToList() // Limit results
				};
			});
		}

		private void SearchInType(ITypeDefinition type, string query, string kind, string assemblyName, List<SearchResult> results)
		{
			// Search type name
			if ((kind == "all" || kind == "type") && type.Name.ToLowerInvariant().Contains(query))
			{
				results.Add(new SearchResult
				{
					Kind = "type",
					Name = type.Name,
					FullName = type.FullName,
					AssemblyName = assemblyName
				});
			}

			// Search methods
			if (kind == "all" || kind == "method")
			{
				foreach (var method in type.Methods)
				{
					if (method.Name.ToLowerInvariant().Contains(query))
					{
						results.Add(new SearchResult
						{
							Kind = "method",
							Name = method.Name,
							FullName = $"{type.FullName}.{method.Name}",
							DeclaringType = type.FullName,
							AssemblyName = assemblyName
						});
					}
				}
			}

			// Search fields
			if (kind == "all" || kind == "field")
			{
				foreach (var field in type.Fields)
				{
					if (field.Name.ToLowerInvariant().Contains(query))
					{
						results.Add(new SearchResult
						{
							Kind = "field",
							Name = field.Name,
							FullName = $"{type.FullName}.{field.Name}",
							DeclaringType = type.FullName,
							AssemblyName = assemblyName
						});
					}
				}
			}

			// Search nested types
			foreach (var nestedType in type.NestedTypes)
			{
				SearchInType(nestedType, query, kind, assemblyName, results);
			}
		}

		private ITypeDefinition FindType(string typeName, string assemblyName = null)
		{
			IEnumerable<LoadedAssembly> assemblies = assemblyTreeModel.AssemblyList.GetAssemblies();

			if (!string.IsNullOrEmpty(assemblyName))
			{
				assemblies = assemblies.Where(a =>
					a.ShortName.Equals(assemblyName, StringComparison.OrdinalIgnoreCase) ||
					a.FileName.Equals(assemblyName, StringComparison.OrdinalIgnoreCase));
			}

			foreach (var assembly in assemblies)
			{
				var typeSystem = assembly.GetTypeSystemOrNull();
				if (typeSystem == null)
					continue;

				var type = typeSystem.MainModule.TopLevelTypeDefinitions
					.FirstOrDefault(t => t.FullName == typeName || t.ReflectionName == typeName);

				if (type != null)
					return type;

				// Also search nested types
				foreach (var topType in typeSystem.MainModule.TopLevelTypeDefinitions)
				{
					var nested = FindNestedType(topType, typeName);
					if (nested != null)
						return nested;
				}
			}

			return null;
		}

		private ITypeDefinition FindNestedType(ITypeDefinition parent, string typeName)
		{
			foreach (var nested in parent.NestedTypes)
			{
				if (nested.FullName == typeName || nested.ReflectionName == typeName)
					return nested;

				var found = FindNestedType(nested, typeName);
				if (found != null)
					return found;
			}
			return null;
		}

		#endregion

		#region Request/Response Models

		public class StatusResponse
		{
			public string Status { get; set; }
			public string IlspyVersion { get; set; }
			public int Port { get; set; }
		}

		public class ErrorResponse
		{
			public string Error { get; set; }
			public string Path { get; set; }
		}

		public class AssembliesResponse
		{
			public List<AssemblyInfo> Assemblies { get; set; }
		}

		public class AssemblyInfo
		{
			public string FileName { get; set; }
			public string ShortName { get; set; }
			public bool IsLoaded { get; set; }
			public bool HasLoadError { get; set; }
		}

		public class SelectedNodeResponse
		{
			public bool HasSelection { get; set; }
			public string NodeType { get; set; }
			public string Text { get; set; }
			public string AssemblyPath { get; set; }
			public string TypeName { get; set; }
			public string MemberName { get; set; }
			public string Namespace { get; set; }
		}

		public class DecompileTypeRequest
		{
			public string TypeName { get; set; }
			public string AssemblyName { get; set; }
		}

		public class DecompileMethodRequest
		{
			public string TypeName { get; set; }
			public string MethodName { get; set; }
			public string AssemblyName { get; set; }
		}

		public class DecompileResponse
		{
			public string Code { get; set; }
			public string TypeName { get; set; }
			public string MemberName { get; set; }
			public string Language { get; set; }
			public string Error { get; set; }
		}

		public class TypesRequest
		{
			public string AssemblyName { get; set; }
		}

		public class TypesResponse
		{
			public string AssemblyName { get; set; }
			public List<TypeInfo> Types { get; set; }
			public string Error { get; set; }
		}

		public class TypeInfo
		{
			public string FullName { get; set; }
			public string Name { get; set; }
			public string Namespace { get; set; }
			public string Kind { get; set; }
			public bool IsPublic { get; set; }
		}

		public class SearchRequest
		{
			public string Query { get; set; }
			public string Kind { get; set; }
		}

		public class SearchResponse
		{
			public string Query { get; set; }
			public string Kind { get; set; }
			public List<SearchResult> Results { get; set; }
			public string Error { get; set; }
		}

		public class SearchResult
		{
			public string Kind { get; set; }
			public string Name { get; set; }
			public string FullName { get; set; }
			public string DeclaringType { get; set; }
			public string AssemblyName { get; set; }
		}

		#endregion
	}
}
