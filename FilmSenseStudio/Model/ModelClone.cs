namespace FilmSenseStudio.Model;

public static class ModelClone
{
    public static ModelObject? DeepClone(ModelObject? src) => src?.DeepClone<ModelObject>();
}
