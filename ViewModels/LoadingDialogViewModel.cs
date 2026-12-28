using System.Collections.Concurrent;
using System.Reflection;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GottaManagePlus.Interfaces;
using GottaManagePlus.Models;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Models.UI;
using Serilog;

namespace GottaManagePlus.ViewModels;

public partial class LoadingDialogViewModel : DialogViewModel
{
    // Cache to store the parameter layout of methods to avoid repeated reflection (concurrent for thread safety)
    private static readonly ConcurrentDictionary<MethodInfo, ParameterInfo[]> MethodCache = new();

    // Private members
    private Delegate _loadingDelegate = null!;
    private object?[] _providedArgs = [];
    private CancellationTokenSource _cts = new();
    private bool _hasAlreadyInitiated;

    // Observable properties
    [ObservableProperty]
    public partial string Title { get; set; } = "Loading...";

    [ObservableProperty]
    public partial string? Status { get; set; } = "Loading...";
    
    [ObservableProperty]
    public partial string ProgressTextFormat { get; set; } = "{1:0}%";

    [ObservableProperty]
    public partial long ProgressMax { get; set; } = 1;

    [ObservableProperty]
    public partial long ProgressValue { get; set; }

    [ObservableProperty]
    public partial string CancelText { get; set; } = "Cancel";

    [ObservableProperty] 
    public partial bool AllowCancellation { get; set; }
    
    [ObservableProperty] 
    public partial bool HideProgressBar { get; set; }
    
    [ObservableProperty]
    public partial Progress<ProgressReport>? Progress { get; set; }
    
    public object? Result { get; private set; }

    public async Task<bool> StartTask()
    {
        if (_hasAlreadyInitiated)
            throw new InvalidOperationException("Loading task has already been called!");

        _hasAlreadyInitiated = true;

        if (Progress != null)
            Progress.ProgressChanged += OnProgressChanged;

        try
        {
            // Get the params
            var parameters = MethodCache[_loadingDelegate.Method];
            var finalArgs = new object?[parameters.Length];
            var providedArgIndex = 0;
            for (var i = 0; i < parameters.Length; i++)
            {
                // Get the param type
                var pType = parameters[i].ParameterType;

                // Assign to CT if it is one
                if (pType == typeof(CancellationToken) || pType == typeof(CancellationToken?))
                {
                    finalArgs[i] = _cts.Token;
                } // Otherwise, check if it is a IProgress
                else if (typeof(IProgress<ProgressReport>).IsAssignableFrom(pType))
                {
                    finalArgs[i] = Progress;
                } 
                // Below them, just use these as arguments
                else if (providedArgIndex < _providedArgs.Length)
                {
                    finalArgs[i] = _providedArgs[providedArgIndex++];
                }
                else
                {
                    finalArgs[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
                }
            }

            // Run the result in a separate thread to not affect UI
            var result = await Task.Run(() =>
            {
                try
                {
                    return _loadingDelegate.DynamicInvoke(finalArgs);
                }
                catch(Exception e)
                {
                    Log.Logger.Error(e, "A loading task has thrown an exception!");
                    return false;
                }
            }).ConfigureAwait(false);
            bool cancellationDone;
            
            switch (result)
            {
                // Installation Result check
                case Task<ModInstallationResult> installTask:
                    var installResult = await installTask;
                    Result = installResult;
                    cancellationDone = _cts.IsCancellationRequested;
                    return !cancellationDone;
                
                // Check for the boolean result
                case Task<bool> boolTask:
                {
                    var success = await boolTask.ConfigureAwait(false);
                    cancellationDone = _cts.IsCancellationRequested;
                    var taskSucceeded = success && !cancellationDone;
                    // Store the outcome so multi-loading dialogs can collect per-task results.
                    Result = taskSucceeded;
                    return taskSucceeded;
                }
                
                // Check for a default task (including Task<T> with other result types,
                // e.g. Task<SnapshotChangeReport>).
                case Task task:
                {
                    await task.ConfigureAwait(false);
                    cancellationDone = _cts.IsCancellationRequested;
                    var taskType = task.GetType();
                    if (taskType.IsGenericType && taskType.GetGenericTypeDefinition() == typeof(Task<>))
                    {
                        object? taskValue = null;
                        try
                        {
                            taskValue = taskType.GetProperty(nameof(Task<int>.Result))?.GetValue(task);
                        }
                        catch (Exception resultEx)
                        {
                            Log.Logger.Warning(resultEx, "Failed to read the result of the loading task.");
                        }

                        Result = taskValue;
                        // A null result from a generic task (e.g. failed profile creation) counts as failure.
                        return taskValue is not null && !cancellationDone;
                    }
                    return !cancellationDone;
                }
                default:
                    // Synchronous delegate results (e.g. a plain bool or a nullable metadata object).
                    Result = result;
                    if (result is bool syncResult)
                        return syncResult;
                    if (_loadingDelegate.Method.ReturnType == typeof(void))
                        return true;
                    return result is not null;
            }
        }
        catch (TargetInvocationException ex) when (ex.InnerException is OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
            // By default, unhandled stuff is skipped
            return false;
        }
        finally
        {
            if (Progress != null)
                Progress.ProgressChanged -= OnProgressChanged;

            // Close mutates UI-bound dialog state, so always do it on the UI thread.
            if (Dispatcher.UIThread.CheckAccess())
                Close();
            else
                Dispatcher.UIThread.Post(Close);
        }
    }

    private void OnProgressChanged(object? sender, ProgressReport e)
    {
        ProgressMax = e.TasksTotal;
        ProgressValue = e.TasksCompleted;
        Status = e.CurrentStatus;
        HideProgressBar = !e.HasTaskProgression;
        ProgressTextFormat = e.UsePercentage ? "{1:0}%" : "{0}/{3}";
    }

    [RelayCommand]
    public void Cancel() => _cts.Cancel();

    /// <summary>
    /// Set up the dialog with the following parameters:
    /// <list type="number">
    ///     <item><description><see cref="string"/> Title (optional)</description></item>
    ///     <item><description><see cref="string"/> Status (optional)</description></item>
    ///     <item><description><see cref="Delegate"/> loadingFunc</description></item>
    ///     <item><description><see cref="object"/>[] args (Optional)</description></item>
    /// </list>
    /// </summary>
    /// <param name="args">The positional arguments as defined in the summary.</param>
    protected override void Setup(params object?[]? args)
    {
        // Throw if null, since there are two required arguments afterward
        ArgumentNullException.ThrowIfNull(args);
        
        // If there are optional arguments in the beginning, increment this value by the amount of optional parameters
        const int delegateHandlingOffset = 2;
        
        // Reset state
        _hasAlreadyInitiated = false;
        Result = null;
        _cts = new CancellationTokenSource();
        Progress = null;
        ProgressValue = 0;
        ProgressMax = 1;

        // Get arguments
        _loadingDelegate = GetValueOrException<Delegate>(args, delegateHandlingOffset);
        
        // The rest of the arguments are for the delegate
        if (args is { Length: > delegateHandlingOffset + 1 })
        {
            _providedArgs = new object?[args.Length - (delegateHandlingOffset + 1)];
            for (var i = 0; i < _providedArgs.Length; i++)
                _providedArgs[i] = args[i + delegateHandlingOffset + 1];
        }
        else
        {
            _providedArgs = [];
        }

        // Retrieve or Cache Method Parameters
        var parameters = MethodCache.GetOrAdd(_loadingDelegate.Method, m => m.GetParameters());

        // Dynamic UI State Detection
        AllowCancellation = parameters.Any(p => p.ParameterType == typeof(CancellationToken) || p.ParameterType == typeof(CancellationToken?));
        HideProgressBar = !parameters.Any(p => typeof(IProgress<ProgressReport>).IsAssignableFrom(p.ParameterType));

        if (!HideProgressBar) // If there's progress bar, there's progress instance
            Progress = new Progress<ProgressReport>();

        // Update UI Elements
        Title = TryGetValue(args, 0, out string? text) ? text : "Loading...";
        Status = TryGetValue(args, 1, out text) ? text : "Loading...";
    }
}