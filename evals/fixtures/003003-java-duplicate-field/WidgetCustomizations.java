import com.azure.autorest.customization.Customization;
import com.azure.autorest.customization.LibraryCustomization;
import com.github.javaparser.ast.Modifier;
import com.github.javaparser.ast.body.ClassOrInterfaceDeclaration;
import org.slf4j.Logger;

public class WidgetCustomizations extends Customization {
    @Override
    public void customize(LibraryCustomization customization, Logger logger) {
        customization.getClass("com.azure.resourcemanager.widget.models", "EmployeeProperties")
            .customizeAst(ast ->
                ast.getClassByName("EmployeeProperties").ifPresent(WidgetCustomizations::addOperationId));
    }

    private static void addOperationId(ClassOrInterfaceDeclaration model) {
        model.addField("String", "operationId", Modifier.Keyword.PRIVATE);
    }
}
