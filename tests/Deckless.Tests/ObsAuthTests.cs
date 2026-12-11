using Deckless.Obs;
using Xunit;

namespace Deckless.Tests;

public class ObsAuthTests
{
    // scripts/check.sh recomputes this value with Python's hashlib, as a separate implementation
    // of the formula in the obs-websocket protocol document.
    [Fact]
    public void Matches_an_independently_computed_value()
    {
        string auth = ObsAuth.BuildAuthString("supersecretpassword", "lM1GncleQOaCu9lT1yeUZhFYnqhsLLP1G5lAGo3ixaI=", "+IxH4CnCiqpX1rM9scsNynZzbOe4KhDeYcTNS3PDaeY=");
        Assert.Equal("1Ct943GAT+6YQUUX47Ia/ncufilbe6+oD6lY+5kaCu4=", auth);
    }

    [Fact]
    public void Changes_with_every_input()
    {
        string a = ObsAuth.BuildAuthString("pw", "salt", "challenge");
        Assert.NotEqual(a, ObsAuth.BuildAuthString("pw2", "salt", "challenge"));
        Assert.NotEqual(a, ObsAuth.BuildAuthString("pw", "salt2", "challenge"));
        Assert.NotEqual(a, ObsAuth.BuildAuthString("pw", "salt", "challenge2"));
    }
}
