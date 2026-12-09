using Lightwarden;

const float miss = float.NaN;
void Check(string name, float[] lows, float[]? upper, byte expected, float low = miss, float high = miss)
{
    byte state = MistFloorSelection.Select(lows, upper ?? [miss,miss,miss,miss,miss], out float l, out float h);
    if (state != expected || !l.Equals(low) || !h.Equals(high))
        throw new Exception($"{name}: got {state} ({l}, {h})");
}
Check("void", [miss,miss,miss,miss,miss], null, 1);
Check("edge sliver", [miss,-20,miss,miss,miss], null, 1);
Check("split ledge", [miss,4,5,20,20], null, 1);
Check("centre alone", [10,miss,miss,miss,miss], null, 2, 10, 10);
Check("sloping floor", [10,7,9,11,13], null, 2, 10, 10);
Check("majority despite deep corner", [miss,-40,9,11,10], null, 2, 10, 10);
Check("two levels despite roof outlier", [2,2,2,2,2], [11,12,13,30,miss], 3, 2, 12);
Check("narrow roof", [2,2,2,2,2], [12,12,miss,miss,miss], 2, 2, 2);
Check("roof below centre", [20,2,2,2,2], [miss,12,12,12,miss], 2, 20, 20);

var plate = new MistTerrainMath.Grid { W=4,H=1, N=[1,8,9,16], Min=[2,2,2,-15], Max=[2,2,3,22] };
var window = new float[2 * MistTerrainMath.Window * MistTerrainMath.Window];
if (MistTerrainMath.Assemble([plate], 0, 0, window) != 4 || window[7] != 22)
    throw new Exception("Plate heights should remain available as ray start hints");
if (MistTerrainMath.Assemble([plate], 0, 0, window, plateOnlyFloor:true) != 1 ||
    window[4] != 2 || window[5] != 2 || window[1] >= window[0] || window[3] >= window[2] || window[7] >= window[6])
    throw new Exception("Plate fallback must reject slivers, sparse and steep cells and publish one floor only");
Console.WriteLine("Terrain regressions passed");
float[] low=[1,1,1,1,1],tops=[6,6,miss,miss,miss];bool[] shade=[true,true,false,false,false],sky=new bool[5];
if(MistFloorSelection.RoofVotes(1,low,tops,shade,sky)!=2 || MistFloorSelection.RoofVotes(6,low,tops,shade,sky)!=0 || MistFloorSelection.RoofVotes(50,low,tops,shade,sky)!=0)throw new Exception("Per-floor shelter votes");
