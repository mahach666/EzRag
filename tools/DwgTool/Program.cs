using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using CSMath;

// dotnet run --project tools/DwgTool -- out.dwg "Title" "line 1" "line 2" ...
if (args.Length < 2)
{
    Console.Error.WriteLine("usage: DwgTool out.dwg \"title\" [\"line\" ...]");
    return 2;
}

var cad = new CadDocument();
cad.Entities.Add(new Line { StartPoint = new XYZ(0, 0, 0), EndPoint = new XYZ(420, 0, 0) });
cad.Entities.Add(new Line { StartPoint = new XYZ(420, 0, 0), EndPoint = new XYZ(420, 297, 0) });
cad.Entities.Add(new Line { StartPoint = new XYZ(420, 297, 0), EndPoint = new XYZ(0, 297, 0) });
cad.Entities.Add(new Line { StartPoint = new XYZ(0, 297, 0), EndPoint = new XYZ(0, 0, 0) });
cad.Entities.Add(new Circle { Center = new XYZ(120, 190, 0), Radius = 40 });
var y = 90.0;
for (var i = 1; i < args.Length; i++)
{
    var title = i == 1;
    cad.Entities.Add(new TextEntity { Value = args[i], InsertPoint = new XYZ(20, y, 0), Height = title ? 7 : 4.5 });
    y -= title ? 12 : 9;
}

using (var writer = new DwgWriter(args[0], cad))
    writer.Write();
return 0;
