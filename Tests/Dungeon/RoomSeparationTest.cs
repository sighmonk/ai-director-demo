using GdUnit4;
using static GdUnit4.Assertions;
using Godot;
using System.Collections.Generic;

namespace ProjectKitchen.Tests.Dungeon;

/// <summary>
/// Deterministic cell separation: repeated runs with the same seed match, sizes and grid alignment
/// are preserved, cells spread apart and realistic cell sets settle within the timeout.
/// </summary>
[TestSuite]
[RequireGodotRuntime]
public partial class RoomSeparationTest
{
    private const int TileSize = 16;

    private static List<Rect2I> OverlappingCells()
    {
        var cells = new List<Rect2I>();
        for (int i = 0; i < 12; i++)
        {
            cells.Add(new Rect2I((i % 4) * 48, (i / 4) * 32, 6 * TileSize, 4 * TileSize));
        }

        return cells;
    }

    private static bool AnyOverlap(List<Rect2I> cells)
    {
        for (int i = 0; i < cells.Count; i++)
        {
            for (int j = i + 1; j < cells.Count; j++)
            {
                Rect2I a = cells[i];
                Rect2I b = cells[j];
                bool overlapX = a.Position.X < b.Position.X + b.Size.X && b.Position.X < a.Position.X + a.Size.X;
                bool overlapY = a.Position.Y < b.Position.Y + b.Size.Y && b.Position.Y < a.Position.Y + a.Size.Y;
                if (overlapX && overlapY)
                {
                    return true;
                }
            }
        }

        return false;
    }

    [TestCase]
    public void SameSeed_ProducesIdenticalLayout()
    {
        List<Rect2I> cells = OverlappingCells();
        var first = new RoomSeparation(cells, TileSize, 111111);
        var second = new RoomSeparation(cells, TileSize, 111111);
        bool firstSettled = false;
        bool secondSettled = false;
        for (int step = 0; step < 600 && (!firstSettled || !secondSettled); step++)
        {
            firstSettled |= first.Step();
            secondSettled |= second.Step();
        }

        AssertBool(firstSettled).IsTrue();
        AssertBool(secondSettled).IsTrue();
        AssertFloat(first.ElapsedSeconds).IsEqual(second.ElapsedSeconds);
        List<Rect2I> firstPositions = first.GetPositions();
        List<Rect2I> secondPositions = second.GetPositions();
        AssertInt(firstPositions.Count).IsEqual(cells.Count);
        for (int i = 0; i < firstPositions.Count; i++)
        {
            AssertObject(firstPositions[i]).IsEqual(secondPositions[i]);
        }
    }

    [TestCase]
    public void DifferentSeed_ProducesDifferentLayout()
    {
        List<Rect2I> cells = OverlappingCells();
        var first = new RoomSeparation(cells, TileSize, 1);
        var second = new RoomSeparation(cells, TileSize, 2);
        for (int step = 0; step < 600; step++)
        {
            first.Step();
            second.Step();
        }

        List<Rect2I> firstPositions = first.GetPositions();
        List<Rect2I> secondPositions = second.GetPositions();
        bool different = false;
        for (int i = 0; i < firstPositions.Count; i++)
        {
            if (!firstPositions[i].Equals(secondPositions[i]))
            {
                different = true;
                break;
            }
        }

        AssertBool(different).IsTrue();
    }

    [TestCase]
    public void SettledCells_KeepSizesAreGridAlignedAndDoNotOverlap()
    {
        List<Rect2I> cells = OverlappingCells();
        var separation = new RoomSeparation(cells, TileSize, 111111);
        bool settled = false;
        for (int step = 0; step < 600 && !settled; step++)
        {
            settled = separation.Step();
        }

        AssertBool(settled).IsTrue();
        List<Rect2I> positions = separation.GetPositions();
        for (int i = 0; i < positions.Count; i++)
        {
            AssertInt(positions[i].Size.X).IsEqual(cells[i].Size.X);
            AssertInt(positions[i].Size.Y).IsEqual(cells[i].Size.Y);
            AssertInt(positions[i].Position.X % TileSize).IsEqual(0);
            AssertInt(positions[i].Position.Y % TileSize).IsEqual(0);
        }

        AssertBool(AnyOverlap(positions)).IsFalse();
    }

    [TestCase]
    public void RoomGeneratorCells_SettleWithinTimeout()
    {
        var generator = new RoomGenerator
        {
            TileSize = TileSize,
            NumberOfCells = 64,
            CellSpawnRadiusX = 60,
            CellSpawnRadiusY = 10,
        };
        try
        {
            generator.SetSeed(111111);
            List<Rect2I> cells = generator.GenerateCells();
            var separation = new RoomSeparation(cells, TileSize, 111111);
            bool settled = false;
            while (!settled && separation.ElapsedSeconds <= 10f)
            {
                settled = separation.Step();
            }

            AssertBool(settled).IsTrue();
            AssertFloat(separation.ElapsedSeconds).IsLess(10f);
            AssertInt(separation.GetPositions().Count).IsEqual(64);
        }
        finally
        {
            generator.Free();
        }
    }
}
