using Godot;

namespace GodotSample;

/// <summary>The main scene's root: counts the spawn timer's ticks on the score label.</summary>
public partial class Main : Node2D
{
    private Label _score = null!;
    private Timer _spawnTimer = null!;
    private int _ticks;

    public override void _Ready()
    {
        _score = GetNode<Label>("ScoreLabel");
        _spawnTimer = GetNode<Timer>("SpawnTimer");
        _spawnTimer.Timeout += OnSpawnTimerTimeout;
        var player = GetNode<Sprite2D>("Player");
        var start = "Score: 0";
        _score.Text = start;

        // The lambda uses two locals, so the compiler moves them into a closure: the debugger still reads them by name.
        _spawnTimer.Timeout += () => GD.Print($"{player.Name} ticked from {start}");
        GD.Print($"Godot sample ready: {Name} with {GetChildCount()} children, player at {player.Position}"); // [main-ready]
    }

    public override void _Process(double delta)
    {
        if (Input.IsActionJustPressed("jump"))
        {
            _ticks = 0;
            _score.Text = "Score: 0";
        }
    }

    private void OnSpawnTimerTimeout()
    {
        _ticks++;
        _score.Text = $"Score: {_ticks}";
    }
}
