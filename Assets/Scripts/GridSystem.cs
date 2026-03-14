using UnityEngine;

public class GridSystem : MonoBehaviour
{
    public float gridSize = 0.5f;

    public Vector3 Snap(Vector3 worldPos)
    {
        return new Vector3(
            Mathf.Round(worldPos.x / gridSize) * gridSize,
            0f,
            Mathf.Round(worldPos.z / gridSize) * gridSize
        );
    }
}
