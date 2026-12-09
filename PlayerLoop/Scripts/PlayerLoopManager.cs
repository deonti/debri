using System;
using System.Collections.Generic;
using Debri.Common;
using Debri.PlayerLoop.Internal;
using UnityEngine;
using UnityPlayerLoopSystem = UnityEngine.LowLevel.PlayerLoopSystem;
using UnityPlayerLoop = UnityEngine.LowLevel.PlayerLoop;

namespace Debri.PlayerLoop
{
  public static class PlayerLoopManager
  {
    internal static IEnumerable<PlayerLoopSystem> Systems => _systems;

    private static readonly List<PlayerLoopSystem> _systems = new();
    private static readonly Dictionary<Type, ExternalSystemUpdater> _externalSystemUpdaters = new();
    private static UnityPlayerLoopSystem _externalSystemsRoot;
    private static bool _isSubsystemListPrepared;

    /// <summary> Adds a subsystem to a parent system </summary>
    /// <param name="handlerInvoker"> Callback that will be invoked for calling the handler </param>
    /// <typeparam name="TParentSystem"> Type of the parent system </typeparam>
    /// <typeparam name="TSubsystem"> Type identifier of added Subsystem </typeparam>
    /// <typeparam name="THandler"> Interface type that contains subsystem handler method </typeparam>
    /// <example>
    /// <code>
    ///   public readonly struct MyPreUpdateSubsystem
    ///   {
    ///     [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    ///     private static void Initialize()
    ///     {
    ///       PlayerLoopManager
    ///         .AddSubsystem&lt;UnityEngine.PlayerLoop.PreUpdate, MyPreUpdateSubsystem, IMyPreUpdateHandler&gt;(
    ///           handlerInvoker: static handler => handler.MyPreUpdate());
    ///     }
    ///   }
    /// 
    ///   public interface IMyPreUpdateHandler
    ///   {
    ///     void MyPreUpdate();
    ///   }
    /// </code>
    /// </example>
    /// <seealso cref="RegisterHandlers"/>
    public static void AddSubsystem<TParentSystem, TSubsystem, THandler>(Invoker<THandler> handlerInvoker)
    {
      if (_isSubsystemListPrepared)
      {
        Debug.LogError("Too late to add subsystems, use [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)].");
        return;
      }

      _systems.Add(new PlayerLoopSystem<THandler, TParentSystem, TSubsystem>(handlerInvoker));
    }

    /// <summary> Adds an external top-level system that is updated manually via <paramref name="updateDelegate"/> </summary>
    /// <param name="updateDelegate"> Delegate to trigger execution of this system and its subsystems </param>
    /// <param name="handlerInvoker"> Callback that will be invoked for calling the handler </param>
    /// <typeparam name="TSystem"> Type identifier of added external system </typeparam>
    /// <typeparam name="THandler"> Interface type that contains system handler method </typeparam>
    public static void AddExternalSystem<TSystem, THandler>(out UnityPlayerLoopSystem.UpdateFunction updateDelegate, Invoker<THandler> handlerInvoker)
    {
      if (_isSubsystemListPrepared)
      {
        Debug.LogError("Too late to add subsystems, use [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)].");
        updateDelegate = static delegate { };
        return;
      }

      if (_externalSystemUpdaters.ContainsKey(typeof(TSystem)))
      {
        Debug.LogError($"External system of type {typeof(TSystem).Name} has already been added.");
        updateDelegate = static delegate { };
        return;
      }

      var updater = new ExternalSystemUpdater();
      _externalSystemUpdaters[typeof(TSystem)] = updater;
      updateDelegate = updater.Update;

      _systems.Add(new PlayerLoopSystem<THandler, ExternalSystems, TSystem>(handlerInvoker));
    }

    /// <summary> Register handlers implemented by owner in all compatible subsystems </summary>
    /// <param name="handlersOwner"> Object that implements subsystem handlers </param>
    /// <returns> Registration token </returns>
    /// <example>
    /// <code>
    ///   public class MyBehaviour : MonoBehaviour, IMyPreUpdateHandler
    ///   {
    ///     private IDisposable _registration;
    /// 
    ///     private void OnEnable()
    ///     {
    ///       _registration = PlayerLoopManager.RegisterHandlers(this);
    ///     }
    /// 
    ///     private void OnDisable()
    ///     {
    ///       _registration.Dispose();
    ///     }
    /// 
    ///     public void MyPreUpdate()
    ///     {
    ///       Debug.Log("MyPreUpdate was called");
    ///     }
    ///   }
    /// </code>
    /// </example>
    /// <seealso cref="AddSubsystem{TParentSystem,TSubsystem,THandler}"/>
    public static IDisposable RegisterHandlers(object handlersOwner)
    {
      if (!_isSubsystemListPrepared)
      {
        Debug.LogError("Too early for register handlers, list of subsystems has not been prepared.");
        return Disposable.Dummy;
      }

      return HandlersRegistration.Pool.Get(handlersOwner);
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
    private static void Initialize()
    {
      _isSubsystemListPrepared = true;
      var playerLoop = new UnityPlayerLoopSystem
      {
        subSystemList = new[]
        {
          new UnityPlayerLoopSystem { type = typeof(ExternalSystems) },
          UnityPlayerLoop.GetCurrentPlayerLoop()
        }
      };

      foreach (PlayerLoopSystem system in _systems)
        system.AddTo(ref playerLoop);

      _externalSystemsRoot = playerLoop.subSystemList[0];
      UnityPlayerLoop.SetPlayerLoop(playerLoop.subSystemList[1]);

      if (_externalSystemsRoot.subSystemList is { Length: > 0 })
        for (int i = 0; i < _externalSystemsRoot.subSystemList.Length; i++)
        {
          Type systemType = _externalSystemsRoot.subSystemList[i].type;
          _externalSystemUpdaters[systemType].Initialize(i);
        }
    }

#if UNITY_EDITOR
    [Common.Editor.FinalizeOnPlayModeExitMethod]
    private static void FinalizeOnPlayModeExit()
    {
      _isSubsystemListPrepared = false;
      var playerLoop = new UnityPlayerLoopSystem
      {
        subSystemList = new[] { _externalSystemsRoot, UnityPlayerLoop.GetCurrentPlayerLoop() }
      };

      foreach (PlayerLoopSystem system in _systems)
      {
        system.SafeDispose();
        system.RemoveFrom(ref playerLoop);
      }

      UnityPlayerLoop.SetPlayerLoop(playerLoop.subSystemList[1]);
      _externalSystemsRoot = default;
      foreach (ExternalSystemUpdater updater in _externalSystemUpdaters.Values)
        updater.SafeDispose();
      _externalSystemUpdaters.Clear();
      _systems.Clear();
    }

    private static void SafeDispose(this IDisposable disposable)
    {
      try
      {
        disposable.Dispose();
      }
      catch (Exception e)
      {
        Debug.LogError(e);
      }
    }
#endif

    private readonly struct ExternalSystems
    {
    }

    private class ExternalSystemUpdater : IDisposable
    {
      private int _index = -1;
      private bool _isValid;

      public void Initialize(int value)
      {
        _index = value;
        _isValid = true;
      }

      public void Update()
      {
        if (!_isValid)
        {
          Debug.LogError("External systems are not initialized or have already been finalized.");
          return;
        }

        Update(ref _externalSystemsRoot.subSystemList[_index]);
      }

      private static void Update(ref UnityPlayerLoopSystem system)
      {
        UnityEngine.Profiling.Profiler.BeginSample(system.type.Name);
        try
        {
          system.updateDelegate?.Invoke();
          if (system.subSystemList is { Length: > 0 })
            for (int i = 0; i < system.subSystemList.Length; i++)
              Update(ref system.subSystemList[i]);
        }
        finally
        {
          UnityEngine.Profiling.Profiler.EndSample();
        }
      }

      public void Dispose() =>
        _isValid = false;
    }
  }
}